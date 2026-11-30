#:property PublishAot=false
#:property ManagePackageVersionsCentrally=false
#:package MongoDB.Driver@3.13.0

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;

var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourcePath())!, ".."));
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };

try
{
    return args switch
    {
        ["image", "publish"] => await PublishImageAsync(),
        ["extension", .. var options] => await BuildExtensionAsync(options),
        ["deploy", var profile, .. var command] => await DeployAsync(profile, command),
        ["ef", "add", var provider, var name] => await EfAsync(provider, ["migrations", "add", name]),
        ["ef", "remove", var provider] => await EfAsync(provider, ["migrations", "remove"]),
        ["ef", "drop", var provider] => await EfAsync(provider, ["database", "drop"]),
        ["ef", "update-tool"] => await RunAsync("dotnet", ["tool", "update", "dotnet-ef"], root),
        ["npm", "set-mirror"] => await SetNpmMirrorAsync(),
        ["dev-cert"] => await ExportDevCertificateAsync(Environment.GetEnvironmentVariable("npm_package_name")),
        ["dev-cert", var name] => await ExportDevCertificateAsync(name),
        _ => Usage(args.Length == 0 || args is ["--help"] ? 0 : 2)
    };
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("已取消或命令超时。");
    return 1;
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static string SourcePath([CallerFilePath] string path = "") => path;

static int Usage(int exitCode)
{
    Console.WriteLine("""
        dotnet tools/RepositoryOps.cs -- image publish
        dotnet tools/RepositoryOps.cs -- extension [--image-name TAG] [--skip-publish] [--full-validate]
        dotnet tools/RepositoryOps.cs -- deploy PROFILE upgrade|logs SERVICE|login SERVICE|init-mongo
        dotnet tools/RepositoryOps.cs -- ef add PROVIDER NAME|remove PROVIDER|drop PROVIDER|update-tool
        dotnet tools/RepositoryOps.cs -- npm set-mirror
        dotnet tools/RepositoryOps.cs -- dev-cert NAME
        PROFILE: rabbit_mongo_influx, zeromq_sharding, zeromq_taos
        """);
    return exitCode;
}

async Task<int> PublishImageAsync()
{
    const string image = "registry.uixe.net/iotsharp/iotsharp:latest";
    await RequireSuccessAsync("docker", ["build", "-t", image, "-f", "IoTSharp/Dockerfile", "."], root);
    await RequireSuccessAsync("docker", ["push", image], root);
    return await RunAsync("docker", ["image", "prune", "-f"], root);
}

async Task<int> BuildExtensionAsync(string[] options)
{
    const string extension = "docker-desktop-extension";
    string image = "iotsharp/iotsharp-dd-extension:0.1.0";
    bool skipPublish = false;
    bool fullValidate = false;
    for (int index = 0; index < options.Length; index++)
    {
        switch (options[index])
        {
            case "--image-name" when index + 1 < options.Length:
                image = options[++index];
                break;
            case "--skip-publish":
                skipPublish = true;
                break;
            case "--full-validate":
                fullValidate = true;
                break;
            default:
                return Usage(2);
        }
    }

    if (!skipPublish)
    {
        string output = Path.Combine(root, extension, "build", "publish");
        if (Directory.Exists(output))
        {
            if (File.GetAttributes(output).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("发布目录不能是链接。");
            Directory.Delete(output, recursive: true);
        }
        await RequireSuccessAsync("dotnet", ["publish", "IoTSharp/IoTSharp.csproj", "-c", "Release", "-o", output, "-p:UseAppHost=false"], root);
    }

    await RequireSuccessAsync("docker", ["extension", "validate", $"{extension}/metadata.json"], root);
    await RequireSuccessAsync("docker", ["build", "-f", $"{extension}/Dockerfile", "-t", image, "."], root);
    return fullValidate ? await RunAsync("docker", ["extension", "validate", image], root) : 0;
}

async Task<int> DeployAsync(string profile, string[] command)
{
    if (profile is not ("rabbit_mongo_influx" or "zeromq_sharding" or "zeromq_taos"))
        return Usage(2);

    string directory = Path.Combine(root, "Deployments", profile);
    switch (command)
    {
        case ["upgrade"]:
            await RequireSuccessAsync("docker", ["compose", "pull"], directory);
            await RequireSuccessAsync("docker", ["compose", "up", "-d"], directory);
            if (profile == "rabbit_mongo_influx")
            {
                await Task.Delay(TimeSpan.FromSeconds(20), cancellation.Token);
                return await InitializeMongoAsync();
            }
            return 0;
        case ["logs", var service]:
            return await RunAsync("docker", profile == "zeromq_sharding"
                ? ["compose", "logs", "--tail", "100", "-f", "--", service]
                : ["compose", "logs", "-ft", "--tail=1000", "--", service], directory, interactive: true);
        case ["login", var service]:
            return await RunAsync("docker", ["compose", "exec", "--", service, "/bin/bash"], directory, interactive: true);
        case ["init-mongo"] when profile == "rabbit_mongo_influx":
            return await InitializeMongoAsync();
        default:
            return Usage(2);
    }
}

async Task<int> InitializeMongoAsync()
{
    var settings = MongoClientSettings.FromConnectionString("mongodb://127.0.0.1:27017/?directConnection=true");
    settings.ServerSelectionTimeout = TimeSpan.FromSeconds(10);
    settings.SocketTimeout = TimeSpan.FromSeconds(10);
    var admin = new MongoClient(settings).GetDatabase("admin");
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
    deadline.CancelAfter(TimeSpan.FromSeconds(30));
    try
    {
        await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetGetStatus", 1), cancellationToken: deadline.Token);
    }
    catch (MongoCommandException error) when (error.CodeName == "NotYetInitialized")
    {
        var members = new BsonArray(Enumerable.Range(1, 3).Select(id => new BsonDocument
        {
            { "_id", id }, { "host", $"mongodb{id}:27017" }, { "priority", 4 - id }
        }));
        var config = new BsonDocument { { "_id", "dbrs" }, { "version", 1 }, { "members", members } };
        await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetInitiate", config), cancellationToken: deadline.Token);
    }
    Console.WriteLine("MongoDB 副本集 dbrs 已初始化。");
    return 0;
}

async Task<int> EfAsync(string provider, string[] operation)
{
    if (!Regex.IsMatch(provider, @"\A[A-Za-z][A-Za-z0-9]*\z"))
        return Usage(2);

    string project = $"IoTSharp.Data.Storage/IoTSharp.Data.{provider}/IoTSharp.Data.{provider}.csproj";
    if (!File.Exists(Path.Combine(root, project)))
        throw new ArgumentException($"找不到 EF 项目 {project}。");

    return await RunAsync("dotnet", ["ef", .. operation, "--context", "IoTSharp.Data.ApplicationDbContext",
        "--startup-project", "IoTSharp/IoTSharp.csproj", "--project", project], root, environment: provider);
}

Task<int> SetNpmMirrorAsync() => OperatingSystem.IsWindows()
    ? RunAsync(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
        ["/d", "/c", "npm", "config", "set", "registry", "https://registry.npmmirror.com"], root)
    : RunAsync("npm", ["config", "set", "registry", "https://registry.npmmirror.com"], root);

Task<int> ExportDevCertificateAsync(string? name)
{
    if (string.IsNullOrWhiteSpace(name) || !Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"))
        throw new ArgumentException("请指定有效的开发证书名称。");

    string baseDirectory = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ASP.NET", "https")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aspnet", "https");
    string certificate = Path.Combine(baseDirectory, name + ".pem");
    string key = Path.Combine(baseDirectory, name + ".key");
    if (File.Exists(certificate) && File.Exists(key))
        return Task.FromResult(0);
    Directory.CreateDirectory(baseDirectory);
    return RunAsync("dotnet", ["dev-certs", "https", "--export-path", certificate, "--format", "Pem", "--no-password"], root);
}

async Task RequireSuccessAsync(string executable, string[] arguments, string directory)
{
    int code = await RunAsync(executable, arguments, directory);
    if (code != 0)
        throw new InvalidOperationException($"{executable} {arguments[0]} 退出，状态 {code}。");
}

async Task<int> RunAsync(string executable, string[] arguments, string directory, bool interactive = false, string? environment = null)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = directory };
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    if (environment is not null)
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
    using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {executable}。");
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
    deadline.CancelAfter(interactive ? TimeSpan.FromHours(8) : TimeSpan.FromMinutes(30));
    try
    {
        await process.WaitForExitAsync(deadline.Token);
        return process.ExitCode;
    }
    finally
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }
}
