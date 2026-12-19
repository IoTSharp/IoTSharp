#:property TargetFramework=net10.0
#:property PublishAot=false
#:property ManagePackageVersionsCentrally=false
#:package Microsoft.Data.Sqlite@10.0.16

using System.Globalization;
using Microsoft.Data.Sqlite;

// 只读检查专用压缩账本。停写后传入下一消费位点，运行中只记录快照，禁止据此补发或确认。
if (args.Length is < 1 or > 2 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("用法  InspectReceiptLedger <telemetry.sqlite> [下一消费位点]");
    return 2;
}

long next = 0;
if (args.Length == 2 && (!long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out next) || next < 1))
    return 2;

try
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(args[0]), Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
    }.ToString());
    db.Open();
    using var command = db.CreateCommand();
    command.CommandText = """
        SELECT AckThrough,
               (SELECT count(*) FROM ReceiptProof WHERE AckThrough IS NULL),
               (SELECT count(*) FROM ReceiptBatch),
               (SELECT count(*) FROM ReceiptSource),
               (SELECT count(*) FROM RuleExecution WHERE Status = 'started'),
               (SELECT count(*) FROM ReceiptSource WHERE
                   CAST(substr(MessageId, length('sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:') + 1) AS INTEGER)
                   > r.AckThrough)
        FROM ReceiptRetention AS r WHERE Id=1
        """;
    using var reader = command.ExecuteReader();
    if (!reader.Read())
        return 3;
    long through = reader.GetInt64(0), pending = reader.GetInt64(1), started = reader.GetInt64(4), ahead = reader.GetInt64(5);
    Console.WriteLine($"through={through} pendingProofs={pending} batches={reader.GetInt64(2)} sources={reader.GetInt64(3)} started={started} ahead={ahead}");
    if (args.Length == 1)
        return 0;
    return through == next - 1 && pending == 0 && started == 0 && ahead == 0 ? 0 : 4;
}
catch (SqliteException ex)
{
    Console.Error.WriteLine($"SQLite error={ex.SqliteErrorCode} extended={ex.SqliteExtendedErrorCode}");
    return 3;
}
