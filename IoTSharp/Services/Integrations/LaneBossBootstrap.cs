#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IoTSharp.Services.Integrations;

/// <summary>仅供本机命令行一次性创建 LaneBoss 授权。公钥来自调用方，服务端不持有解密私钥。</summary>
internal static class LaneBossBootstrap
{
    private const string ApplicationName = "LaneBoss";

    /// <summary>仅接受选项、公钥和密文文件绝对路径。返回 0 表示成功，非零时保留已写出的密文供核对。</summary>
    internal static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken token)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var stop = deadline.Token;
            stop.ThrowIfCancellationRequested();
            if (args is not ["--bootstrap-laneboss", var keyPath, var outputPath]
                || !LocalPath(keyPath) || !LocalPath(outputPath))
                return Fail();

            using var publicKey = RSA.Create();
            await ReadPublicKeyAsync(publicKey, keyPath, stop);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var applications = scope.ServiceProvider.GetRequiredService<IntegrationApplicationService>();

            // 先保留不一致及缺失的外键再检查唯一性，避免筛掉异常绑定后误将另一个租户视为唯一归属。
            var owners = await db.Device.AsNoTracking()
                .Where(d => d.DeviceType == DeviceType.Device && !d.Deleted
                    && d.Product != null && !d.Product.Deleted && d.Product.Name == "LaneApp")
                .Select(d => new
                {
                    d.TenantId,
                    ProductTenantId = EF.Property<Guid?>(d.Product, "TenantId"),
                    d.Product.Name
                })
                .Distinct().Take(2).ToArrayAsync(stop);
            if (owners.Length != 1 || owners[0].Name != "LaneApp"
                || owners[0].TenantId is not Guid tenantId || tenantId == Guid.Empty || owners[0].ProductTenantId != tenantId)
                return Fail();

            var owner = new IntegrationOwner(tenantId, null, "local:laneboss-bootstrap");
            // 稳定主键由租户和用途决定。即使多个进程并发通过预检查，数据库也只能提交一次。
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"IoTSharp:LaneBoss:v1:{tenantId:D}"));
            var id = new Guid(digest.AsSpan(0, 16));
            if (await applications.Owned(owner).AnyAsync(app => app.Id == id || app.Name == ApplicationName, stop))
                return Fail();

            await applications.CreateAsync(owner, ApplicationName, stop, id,
                credential => WriteEnvelope(publicKey, outputPath, credential, stop));
            Console.WriteLine($"LaneBoss 初始化成功。租户 ID {tenantId:D}");
            return 0;
        }
        catch (Exception)
        {
            // 文件、数据库和加密异常可能包含敏感上下文，禁止向命令行输出原始异常。
            return Fail();
        }
    }

    private static bool LocalPath(string path)
        => Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
            && !path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>限制输入长度，只接受单个 SPKI 或 PKCS#1 RSA 公钥。拒绝私钥、混合块和弱公钥。</summary>
    private static async Task ReadPublicKeyAsync(RSA key, string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        if (file.Length is < 1 or > 16384)
            throw new InvalidDataException();
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        var pem = Encoding.ASCII.GetString(bytes).Trim();
        if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Location] != pem
            || pem[fields.Label] is not ("PUBLIC KEY" or "RSA PUBLIC KEY"))
            throw new InvalidDataException();

        var encoded = Convert.FromBase64String(pem[fields.Base64Data]);
        int read;
        if (pem[fields.Label] == "PUBLIC KEY")
            key.ImportSubjectPublicKeyInfo(encoded, out read);
        else
            key.ImportRSAPublicKey(encoded, out read);
        if (read != encoded.Length || key.KeySize < 2048)
            throw new InvalidDataException();
    }

    /// <summary>先独占创建并同步密文，再由业务服务提交应用。提交结果未知时不删除交付物，不覆盖原文件。</summary>
    private static void WriteEnvelope(RSA key, string path, IntegrationCredential credential, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var clear = JsonSerializer.SerializeToUtf8Bytes(new { clientId = credential.ClientId, clientSecret = credential.ClientSecret });
        try
        {
            var encrypted = key.Encrypt(clear, RSAEncryptionPadding.OaepSHA256);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(encrypted);
            file.Flush(flushToDisk: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static int Fail()
    {
        Console.Error.WriteLine("LaneBoss 初始化失败。请核对归属、已有应用及密文状态。");
        return 1;
    }
}
