#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data.Extensions;
using Microsoft.EntityFrameworkCore;

namespace IoTSharp.Data;

/// <summary>
/// 单写者属性比较。先在内存暂存候选，值变化且已确认提交后才能作为下次比较基准。
/// 本地文件仅记录未写入属性表的逐键时间，避免进程重启后乱序旧值覆盖最新状态。
/// </summary>
public sealed class QueuedAttributeDeltaCache : IDisposable
{
    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly FileStream _lease;
    private readonly int _capacity;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DeviceState> _devices = [];
    private readonly Queue<Guid> _order = new();
    private readonly HashSet<(Guid Device, string Key)> _invalidated = [];
    private bool _saving;
    private int _entries;
    private long _bytes;
    private const long MaxBytes = 128L * 1024 * 1024;
    private const int MaxDeviceKeys = 4096;

    private sealed record DeviceState(Guid Tenant, Dictionary<string, long> Times)
    {
        internal Dictionary<string, AttributeLatest> Values { get; } = new(StringComparer.Ordinal);
        internal long LoadedAt { get; init; }
    }

    private sealed record Prepared(Guid Device, DateTime Utc, Dictionary<string, AttributeLatest> Fields);

    /// <summary>目录由部署提供，绑定一个数据库及消费组。只允许同一进程独占，禁止使用临时缓存代替持久挂载。</summary>
    public QueuedAttributeDeltaCache(string directory, int capacity, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("属性顺序水位必须是独立的持久化绝对路径。", nameof(directory));
        if (capacity is < 1 or > 2_000_000)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _root = Path.GetFullPath(directory);
        var root = Directory.CreateDirectory(_root);
        if (root.LinkTarget != null || root.Parent == null)
            throw new InvalidOperationException("属性水位不能位于根目录或链接目录。");
        _lease = File.Open(Path.Combine(_root, "attribute-observation-v1.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        ApplicationDbContext.AttributeWriting += Invalidate;
    }

    private void Invalidate(Guid id, string key)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(id, out var state) && state.Values.Remove(key, out var row))
            {
                _entries--;
                _bytes -= Estimate(row);
            }
            if (_saving && _invalidated.Count < 8192)
                _invalidated.Add((id, key));
        }
    }

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    private string PathFor(Guid tenant, Guid device) => Path.Combine(_root, $"{tenant:N}-{device:N}.clock");

    private DeviceState Load(Guid tenant, Guid device)
    {
        var path = PathFor(tenant, device);
        var info = new FileInfo(path);
        if (!info.Exists)
            return new(tenant, new(StringComparer.Ordinal)) { LoadedAt = _clock.GetTimestamp() };
        if (info.LinkTarget != null || info.Length is < 2 or > 4194304)
            throw new InvalidDataException("属性时间文件无效。");
        using var input = info.OpenRead();
        var times = JsonSerializer.Deserialize<Dictionary<string, long>>(input, new JsonSerializerOptions
        {
            AllowDuplicateProperties = false
        });
        if (times == null || times.Count > MaxDeviceKeys || times.Any(p => p.Value < 0 || p.Value > DateTime.MaxValue.Ticks))
            throw new InvalidDataException("属性时间文件损坏，不能确认消息。");
        return new(tenant, times) { LoadedAt = _clock.GetTimestamp() };
    }

    private void Persist(Guid tenant, Guid device, Dictionary<string, long> times)
    {
        var path = PathFor(tenant, device);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool owned = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                JsonSerializer.Serialize(stream, times);
                if (stream.Length > 4194304)
                    throw new InvalidDataException("设备时间文件超限。");
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
            owned = false;
        }
        finally
        {
            if (owned && Path.GetDirectoryName(temp) == _root)
                File.Delete(temp);
        }
    }

    private static object? Scalar(AttributeLatest row) =>
        row.Type == DataType.DateTime ? row.Value_DateTime : row.ToObject();

    private static bool Same(AttributeLatest a, AttributeLatest b) =>
        a.Type == b.Type && (a.Type == DataType.Binary
            ? a.Value_Binary != null && b.Value_Binary != null && a.Value_Binary.AsSpan().SequenceEqual(b.Value_Binary)
            : Equals(Scalar(a), Scalar(b)));

    private static long Estimate(AttributeLatest row) => 320L + 2L * row.KeyName.Length +
        (Scalar(row) switch { string s => s.Length * 2L, byte[] bytes => bytes.Length, _ => 16 });

    private void Remove(Guid id)
    {
        if (!_devices.Remove(id, out var prior))
            return;
        _entries -= prior.Values.Count;
        _bytes -= prior.Values.Values.Sum(Estimate);
    }

    /// <summary>调用方必须先核实设备、租户、规则和字段权限。只处理该批提交，失败不发布候选值。</summary>
    internal async Task<bool> SaveAsync(ApplicationDbContext context, Guid tenant,
        IReadOnlyCollection<PlayloadData> messages, IQueuedAttributeDeltaWriter writer, CancellationToken stop)
    {
        if (tenant == Guid.Empty || messages.Count is < 1 or > 16 || messages.Any(m =>
            m.DataSide != DataSide.ClientSide || m.DeviceId == Guid.Empty || !m.HasExplicitTimestamp ||
            m.DataCatalog != DataCatalog.AttributeData || m.MsgBody is not { Count: > 0 and <= 1024 }
            || messages.Count > 1 && m.MsgBody.Count > 64)
            || messages.Select(m => m.DeviceId).Distinct().Count() != messages.Count)
            return false;
        var batch = new List<Prepared>(messages.Count);
        foreach (var message in messages)
        {
            stop.ThrowIfCancellationRequested();
            var fields = new Dictionary<string, AttributeLatest>(StringComparer.Ordinal);
            var time = Utc(message.ts);
            foreach (var item in message.ToDictionary())
            {
                if (string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 512
                    || DataExtension.IsReservedCollectionConfigurationKey(item.Key))
                    return false;
                var row = new AttributeLatest { Catalog = DataCatalog.AttributeLatest, DeviceId = message.DeviceId,
                    KeyName = item.Key, DateTime = time, DataSide = message.DataSide };
                row.FillKVToMe(item);
                if (Scalar(row) == null)
                    return false;
                if (row.Value_Binary != null)
                    row.Value_Binary = row.Value_Binary.ToArray();
                fields.Add(item.Key, row);
            }
            if (fields.Count == 0)
                return false;
            batch.Add(new Prepared(message.DeviceId, time, fields));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(150));
        await _writer.WaitAsync(timeout.Token);
        try
        {
            lock (_gate)
                _saving = true;
            return await ApplyAsync(context, writer, tenant, batch, timeout.Token);
        }
        finally
        {
            lock (_gate)
            {
                _saving = false;
                _invalidated.Clear();
            }
            _writer.Release();
        }
    }

    private async Task<bool> ApplyAsync(ApplicationDbContext context, IQueuedAttributeDeltaWriter writer, Guid tenant,
        List<Prepared> batch, CancellationToken token)
    {
        var states = new Dictionary<Guid, DeviceState>();
        var read = new List<Guid>();
        int hits = 0, misses = 0, ignored = 0, unchanged = 0, inserted = 0;
        foreach (var input in batch)
        {
            token.ThrowIfCancellationRequested();
            DeviceState? state;
            lock (_gate)
            {
                _devices.TryGetValue(input.Device, out state);
                if (state != null && (state.Tenant != tenant || _clock.GetElapsedTime(state.LoadedAt) >= TimeSpan.FromMinutes(5)))
                    state = null;
            }
            state ??= Load(tenant, input.Device);
            states.Add(input.Device, state);
            // 变化项以最新数据库快照为准，避免覆盖手工修改。全部命中时不查询属性表。
            bool need = false;
            lock (_gate)
            {
                foreach (var (key, field) in input.Fields)
                {
                    if (state.Values.TryGetValue(key, out var prior))
                    {
                        hits++;
                        need |= !Same(prior, field);
                    }
                    else
                    {
                        misses++;
                        need = true;
                    }
                }
            }
            if (need)
                read.Add(input.Device);
        }

        Dictionary<(Guid, string), AttributeLatest> existing = [];
        if (read.Count > 0)
        {
            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributePreRead);
            var ids = read.ToArray();
            var rows = await context.AttributeLatest.AsNoTracking().Where(a => ids.Contains(a.DeviceId))
                .Take(MaxDeviceKeys + 1).ToListAsync(token);
            if (rows.Count > MaxDeviceKeys)
            {
                if (batch.Count == 1)
                    throw new InvalidDataException("单设备属性预读超限，保留原消费位点。");
                return false;
            }
            existing = rows.ToDictionary(a => (a.DeviceId, a.KeyName));
        }

        var delta = new List<QueuedAttributeDelta>();
        var publish = new Dictionary<Guid, Dictionary<string, AttributeLatest>>();
        var clocks = new Dictionary<Guid, Dictionary<string, long>>();
        foreach (var input in batch)
        {
            token.ThrowIfCancellationRequested();
            var state = states[input.Device];
            var next = new Dictionary<string, AttributeLatest>(StringComparer.Ordinal);
            var times = new Dictionary<string, long>(state.Times, StringComparer.Ordinal);
            bool cold = read.Contains(input.Device);
            foreach (var (key, incoming) in input.Fields)
            {
                AttributeLatest? previous;
                if (cold)
                    existing.TryGetValue((input.Device, key), out previous);
                else
                {
                    lock (_gate)
                        state.Values.TryGetValue(key, out previous);
                    if (previous == null)
                        throw new DbUpdateConcurrencyException("属性在比较时发生变动。");
                }
                var observed = Math.Max(times.GetValueOrDefault(key), previous == null ? 0 : Utc(previous.DateTime).Ticks);
                if (input.Utc.Ticks < observed)
                {
                    ignored++;
                    if (previous != null)
                        next[key] = previous;
                    continue;
                }
                if (previous != null && Same(previous, incoming))
                {
                    unchanged++;
                    next[key] = previous;
                    if (input.Utc.Ticks > observed)
                        times[key] = input.Utc.Ticks;
                    continue;
                }
                if (previous == null)
                    inserted++;
                else
                    incoming.DataSide = previous.DataSide;
                delta.Add(new(incoming, previous));
                next[key] = incoming;
                times.Remove(key);
            }
            if (times.Count > MaxDeviceKeys)
                throw new InvalidDataException("设备属性水位数量超限。");
            publish.Add(input.Device, next);
            clocks.Add(input.Device, times);
        }
        using var save = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributeSaveChanges);
        if (delta.Count > 0)
        {
            using var command = SonnetMqProcessingMetrics.BeginAttributeSaveChanges();
            try
            {
                if (await writer.UpsertAsync(context, delta, token) != delta.Count)
                    throw new DbUpdateConcurrencyException("差量属性写入行数不符，保留原位点。");
            }
            catch
            {
                lock (_gate)
                    foreach (var input in batch)
                        Remove(input.Device);
                throw;
            }
        }

        // 先确保持久水位可供重启恢复，再发布缓存并返回成功。写文件失败时不得确认原消息。
        foreach (var input in batch)
        {
            token.ThrowIfCancellationRequested();
            var id = input.Device;
            var state = states[id];
            var times = clocks[id];
            if (times.Count != state.Times.Count || times.Any(p => !state.Times.TryGetValue(p.Key, out var t) || t != p.Value))
                Persist(tenant, id, times);
            lock (_gate)
            {
                var refreshed = new DeviceState(tenant, times) { LoadedAt = state.LoadedAt };
                foreach (var (key, row) in state.Values)
                    refreshed.Values[key] = row;
                foreach (var (key, row) in publish[id])
                    if (_invalidated.Count < 8192 && !_invalidated.Contains((id, key)))
                        refreshed.Values[key] = row;
                bool known = _devices.ContainsKey(id);
                Remove(id);
                _devices[id] = refreshed;
                if (!known)
                    _order.Enqueue(id);
                _entries += refreshed.Values.Count;
                _bytes += refreshed.Values.Values.Sum(Estimate);
                int budget = _order.Count;
                for (int i = 0; i < budget && (_entries > _capacity || _bytes > MaxBytes || _devices.Count > 32768); i++)
                    Remove(_order.Dequeue());
            }
        }
        SonnetMqProcessingMetrics.RecordCache("hit", hits);
        SonnetMqProcessingMetrics.RecordCache("miss", misses);
        SonnetMqProcessingMetrics.RecordCache("written", delta.Count);
        SonnetMqProcessingMetrics.RecordAttributeFields("inserted", inserted);
        SonnetMqProcessingMetrics.RecordAttributeFields("changed", delta.Count - inserted);
        SonnetMqProcessingMetrics.RecordAttributeFields("unchanged", unchanged);
        SonnetMqProcessingMetrics.RecordAttributeFields("older", ignored);
        return true;
    }

    public void Dispose()
    {
        ApplicationDbContext.AttributeWriting -= Invalidate;
        _lease.Dispose();
        _writer.Dispose();
    }
}

internal static partial class SonnetMqProcessingMetrics
{
    private static class CacheCounters
    {
        internal static readonly Counter<long> Fields = Meter.CreateCounter<long>("attribute.cache", "{field}");
    }

    internal static void RecordCache(string kind, int count)
    {
        if (count > 0)
            CacheCounters.Fields.Add(count, new KeyValuePair<string, object?>("kind", kind));
    }
}
