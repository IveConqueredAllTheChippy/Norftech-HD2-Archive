// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BuildArchiver.Core;

/// <summary>
/// A deduplicating chunk store, in the layout of the original archive walk:
/// <code>
/// chunks/&lt;sha[:2]&gt;/&lt;sha&gt;.z | .raw   every distinct chunk once (zlib, or raw when that is not smaller)
/// manifests/&lt;depot&gt;_&lt;manifest&gt;.manifest   Steam manifests, file names decrypted
/// index/&lt;date&gt;_&lt;branch&gt;.json.gz   one readable index per build
/// state.json, plan.json, walk.log
/// </code>
/// Chunks are named by the SHA-1 of their uncompressed contents (Steam's chunk id).
/// </summary>
public sealed class ChunkStore
{
    public string Root { get; }
    public string ChunksDir => Path.Combine(Root, "chunks");
    public string IndexDir => Path.Combine(Root, "index");
    public string ManifestsDir => Path.Combine(Root, "manifests");
    string StatePath => Path.Combine(Root, "state.json");
    public string LogPath => Path.Combine(Root, "walk.log");

    readonly HashSet<string> known = new(StringComparer.Ordinal);
    readonly object sync = new();

    public List<string> Done { get; } = new();
    public long RawBytes { get; private set; }
    public long StoredBytes { get; private set; }

    ChunkStore(string root) => Root = root;

    /// <summary>Opens (or creates) the store and lists the chunks it holds.</summary>
    public static ChunkStore Open(string root)
    {
        var s = new ChunkStore(root);
        Directory.CreateDirectory(s.ChunksDir);
        Directory.CreateDirectory(s.IndexDir);
        Directory.CreateDirectory(s.ManifestsDir);
        foreach (var dir in Directory.EnumerateDirectories(s.ChunksDir))
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".tmp", StringComparison.Ordinal))
                    continue;
                var dot = name.IndexOf('.');
                s.known.Add(dot < 0 ? name : name[..dot]);
            }
        if (File.Exists(s.StatePath))
        {
            var state = JsonNode.Parse(File.ReadAllText(s.StatePath))!.AsObject();
            foreach (var d in state["done"]?.AsArray() ?? new JsonArray())
                s.Done.Add(d!.GetValue<string>());
            var stats = state["stats"]?.AsObject();
            s.RawBytes = stats?["raw_bytes"]?.GetValue<long>() ?? 0;
            s.StoredBytes = stats?["stored_bytes"]?.GetValue<long>() ?? 0;
        }
        return s;
    }

    public int ChunkCount { get { lock (sync) return known.Count; } }

    public bool Has(string sha) { lock (sync) return known.Contains(sha); }

    /// <summary>Stores one chunk (already checked against its name). Returns the bytes written.</summary>
    public long Put(string sha, ReadOnlySpan<byte> data)
    {
        var dir = Path.Combine(ChunksDir, sha[..2]);
        Directory.CreateDirectory(dir);
        var packed = new MemoryStream(data.Length / 2 + 64);
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(data);
        string path;
        ReadOnlySpan<byte> payload;
        if (packed.Length < data.Length * 0.97)
        {
            path = Path.Combine(dir, sha + ".z");
            payload = packed.GetBuffer().AsSpan(0, (int)packed.Length);
        }
        else
        {
            path = Path.Combine(dir, sha + ".raw");
            payload = data;
        }
        var tmp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            f.Write(payload);
        File.Move(tmp, path, overwrite: true);
        lock (sync)
        {
            known.Add(sha);
            RawBytes += data.Length;
            StoredBytes += payload.Length;
        }
        return payload.Length;
    }

    /// <summary>Reads a stored chunk back (uncompressed).</summary>
    public byte[] Get(string sha)
    {
        var basePath = Path.Combine(ChunksDir, sha[..2], sha);
        if (File.Exists(basePath + ".z"))
        {
            using var z = new ZLibStream(File.OpenRead(basePath + ".z"), CompressionMode.Decompress);
            var ms = new MemoryStream();
            z.CopyTo(ms);
            return ms.ToArray();
        }
        return File.ReadAllBytes(basePath + ".raw");
    }

    public string ManifestPath(string depot, string manifest) => Path.Combine(ManifestsDir, $"{depot}_{manifest}.manifest");

    public bool IsDone(PlannedBuild b) => Done.Contains(b.Key);

    /// <summary>Writes the build's index and marks it done.</summary>
    public void FinishBuild(PlannedBuild build, IReadOnlyList<IndexFile> files)
    {
        var path = Path.Combine(IndexDir, build.IndexFileName);
        var tmp = path + ".tmp";
        using (var f = File.Create(tmp))
        using (var gz = new GZipStream(f, CompressionLevel.Optimal))
        using (var w = new Utf8JsonWriter(gz))
        {
            w.WriteStartObject();
            w.WriteString("date", build.Date);
            w.WriteString("branch", build.Branch);
            w.WriteString("title", build.Title);
            w.WriteStartArray("pairs");
            foreach (var p in build.Pairs)
            {
                w.WriteStartArray();
                w.WriteStringValue(p.Depot);
                w.WriteStringValue(p.Manifest);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteStartArray("files");
            foreach (var file in files)
            {
                w.WriteStartObject();
                w.WriteString("name", file.Name);
                w.WriteNumber("size", file.Size);
                w.WriteNumber("flags", file.Flags);
                w.WriteString("sha", file.Sha);
                w.WriteStartArray("chunks");
                foreach (var c in file.Chunks)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(c.Sha);
                    w.WriteNumberValue(c.Offset);
                    w.WriteNumberValue(c.Length);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        File.Move(tmp, path, overwrite: true);
        if (!Done.Contains(build.Key))
            Done.Add(build.Key);
        SaveState();
    }

    public void SaveState()
    {
        JsonObject state;
        lock (sync)
            state = new JsonObject
            {
                ["done"] = new JsonArray(Done.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
                ["stats"] = new JsonObject { ["raw_bytes"] = RawBytes, ["stored_bytes"] = StoredBytes },
            };
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, StatePath, overwrite: true);
    }

    public void SavePlan(IEnumerable<PlannedBuild> plan)
    {
        var arr = new JsonArray();
        foreach (var b in plan)
            arr.Add(new JsonObject
            {
                ["key"] = b.Key,
                ["date"] = b.Date,
                ["branch"] = b.Branch,
                ["title"] = b.Title,
                ["pairs"] = new JsonArray(b.Pairs.Select(p => (JsonNode)new JsonArray(p.Depot, p.Manifest)).ToArray()),
            });
        File.WriteAllText(Path.Combine(Root, "plan.json"), arr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}\n";
        lock (sync)
            File.AppendAllText(LogPath, line, Encoding.UTF8);
    }
}

public sealed record IndexChunk(string Sha, long Offset, long Length);

public sealed record IndexFile(string Name, long Size, int Flags, string Sha, IReadOnlyList<IndexChunk> Chunks);
