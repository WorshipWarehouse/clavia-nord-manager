using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NordSampleManager.Protocol.Commands;
using NordSampleManager.Protocol.Framing;

namespace NordSampleManager.Protocol.Transport;

/// <summary>
/// Offline stand-in for an attached Nord Stage 3. It answers the same protocol frames as the
/// real device, using a snapshot generated from the Nord Sound Manager HTML exports
/// (see RE/scripts/generate_snapshot.py). Changes (delete, swap, rename, install) are kept
/// in memory only and are lost when the app closes.
/// </summary>
public sealed class SimulatedNordDevice : INordDevice
{
    private const uint PianoLibraryId = 0x01;
    private const uint SampLibraryId = 0x05;
    private const uint ProgramLibraryId = 0x07;
    private const uint SynthLibraryId = 0x08;
    private const uint SongLibraryId = 0x09;

    // Placeholder sizes for program download replies (the HTML export has no file sizes).
    private const uint ProgramDownloadBytes = 2048;

    private const long BlockSize = 128 * 1024;
    private const uint PianoFreeBlocks = 550;

    private readonly Queue<byte[]> replies = new();
    private readonly Snapshot snapshot;
    private uint selectedLibrary = ProgramLibraryId;
    private bool connected;

    public SimulatedNordDevice() => snapshot = LoadSnapshot();

    public bool IsConnected => connected;
    public ushort VendorId => NordDeviceIds.VendorId;
    public ushort ProductId => NordDeviceIds.ProductId;
    public byte BulkOutEndpoint => 0x03;
    public byte BulkInEndpoint => 0x82;

    public event EventHandler? Disconnected { add { } remove { } }

    public Task ConnectAsync(CancellationToken ct = default)
    {
        connected = true;
        return Task.CompletedTask;
    }

    public Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
    {
        if (!IsConnected)
            throw new NordException(new NordError.DeviceDisconnected("Not connected."));
        if (MessageParser.TryParse(frame, out var message))
            Handle(message);
        return Task.CompletedTask;
    }

    public Task<ReadOnlyMemory<byte>> ReceiveAsync(int maxLength, CancellationToken ct = default)
    {
        if (!IsConnected)
            throw new NordException(new NordError.DeviceDisconnected("Not connected."));
        if (replies.TryDequeue(out var reply))
            return Task.FromResult<ReadOnlyMemory<byte>>(reply);
        throw new NordException(new NordError.TransferTimeout("Simulated device has no reply queued."));
    }

    public void Dispose() => connected = false;

    // ---------------------------------------------------------------- dispatch

    private void Handle(NordMessage msg)
    {
        var payload = msg.Payload.Span;

        if (msg.Command == NordCommands.CmdInit)
        {
            EnqueueReply(NordCommands.CmdInit, 0, 3,
                [0x05, 0x06, 0x01, 0x07, 0x00, 0x0a, 0x02, 0x0c, 0x0a, 0x0d, 0x00]);
            return;
        }

        if (msg.Command == NordCommands.CmdStatus)
        {
            EnqueueReply(NordCommands.CmdStatus, msg.Param1, 3, [0, 0, 0, 0]);
            return;
        }

        if (msg.Command != NordCommands.CmdQuery) return;

        switch (msg.Param2)
        {
            case 0x02 when payload.Length >= 4: HandleListQuery(ReadU32(payload, 0)); break;
            case 0x04 when payload.Length >= 4: HandleLibrarySelect(ReadU32(payload, 0)); break;
            case 0x08 when payload.Length >= 4: HandleLibraryInfo(ReadU32(payload, 0)); break;
            case 0x20 when payload.Length >= 12: HandleIterator(ReadU32(payload, 0), ReadU32(payload, 4)); break;
            case 0x1e when payload.Length >= 8: HandleRequestItemBasic(ReadU32(payload, 0), ReadU32(payload, 4)); break;
            case 0x28 when payload.Length >= 8: HandleRequestItemDetail(ReadU32(payload, 0), ReadU32(payload, 4)); break;
            case 0x06: EnqueueQuery(0x07, [0, 0, 0, 0]); break;
            case 0x14 when payload.Length >= 8: HandleDelete(ReadU32(payload, 0), ReadU32(payload, 4)); break;
            case 0x1a when payload.Length >= 16:
                HandleSwap(ReadU32(payload, 0), ReadU32(payload, 4), ReadU32(payload, 8), ReadU32(payload, 12));
                break;
            case 0x33 when payload.Length >= 12:
                HandleEditItemOpen(ReadU32(payload, 0), ReadU32(payload, 4), ReadU32(payload, 8));
                break;
            case 0x1c when payload.Length >= 12: HandleWriteName(payload); break;
            case 0x0c when payload.Length >= 8: HandleRequestDownload(ReadU32(payload, 0), ReadU32(payload, 4)); break;
            case 0x12 when payload.Length >= 16:
                HandleStartTransfer(ReadU32(payload, 0), ReadU32(payload, 4), ReadU32(payload, 12));
                break;
            case 0x0e when payload.Length >= 8: EnqueueQuery(0x0f, BuildTriple(0, ReadU32(payload, 0), ReadU32(payload, 4))); break;
            case 0x0a when payload.Length >= 28: HandleUploadMetadata(payload); break;
            case 0x10 when payload.Length >= 16: EnqueueQuery(0x11, BuildTriple(0, ReadU32(payload, 0), ReadU32(payload, 4))); break;
            case 0x23: break;  // FlashCompactAck — no reply
            case 0x26: EnqueueQuery(0x27, BuildQuad(0, 1, 1, 0)); break;
        }
    }

    private void HandleListQuery(uint selector)
    {
        var entries = new List<(string Name, uint Capacity)>();
        switch (selector)
        {
            case 0x01:
                foreach (var cat in snapshot.PianoCategories) entries.Add((cat, 20));
                break;
            case 0x07:
                for (var i = 0; i < 16; i++) entries.Add(($"Bank {(char)('A' + i)}", 25));
                break;
            case 0x02:
            case 0x06:
                entries.Add(("Bank 1", 100));
                break;
            case 0x03:
                entries.Add(("Bank 1", 9));
                break;
            case 0x04:
                entries.Add(("Bank 1", 400));
                break;
            case 0x05:
                entries.Add(("Samp Lib", 400));
                break;
            case 0x08:
            case 0x09:
                for (var i = 1; i <= 8; i++) entries.Add(($"Bank {i}", 50));
                break;
            default:
                entries.Add(("Bank 1", 100));
                break;
        }

        EnqueueQuery(0x03, BuildListPayload(selector, entries));
    }

    private void HandleLibrarySelect(uint library)
    {
        selectedLibrary = library;
        EnqueueQuery(0x05, BuildPair(0, library));
    }

    private void HandleLibraryInfo(uint library)
    {
        var payload = new byte[24];
        switch (library)
        {
            case PianoLibraryId:
            {
                long usedBlocks = 0;
                foreach (var p in snapshot.Pianos)
                    usedBlocks += (p.Size + BlockSize - 1) / BlockSize;
                WriteU32(payload, 4, (uint)snapshot.Pianos.Count);
                WriteU32(payload, 8, (uint)usedBlocks);
                WriteU32(payload, 16, PianoFreeBlocks);
                break;
            }
            case SampLibraryId:
            {
                long usedBlocks = 0;
                foreach (var s in snapshot.Samples)
                    usedBlocks += (s.Size + BlockSize - 1) / BlockSize;
                uint freeBlocks = snapshot.SampFreeBlocks;
                WriteU32(payload, 4, (uint)snapshot.Samples.Count);
                WriteU32(payload, 12, (uint)(usedBlocks + freeBlocks));
                WriteU32(payload, 16, freeBlocks);
                break;
            }
            case ProgramLibraryId:
                WriteU32(payload, 4, (uint)snapshot.Programs.Count);
                break;
            case SynthLibraryId:
                WriteU32(payload, 4, (uint)snapshot.Synths.Count);
                break;
            case SongLibraryId:
                WriteU32(payload, 4, (uint)snapshot.Songs.Count);
                break;
        }
        EnqueueQuery(0x09, payload);
    }

    private void HandleIterator(uint first, uint second)
    {
        // [bankIndex, 0xffffffff, 0] = open bank; [bank, lastItem, 0] = ACK item.
        if (second == 0xFFFF_FFFFu)
        {
            var indexes = ItemIndexesInBank(first);
            if (indexes.Count == 0)
                EnqueueQuery(0x21, BuildTriple(1, first, 0));
            else
                EnqueueQuery(0x21, BuildTriple(0, first, (uint)indexes[0]));
            return;
        }

        var all = ItemIndexesInBank(first);
        var next = all.Where(i => i > second).ToList();
        if (next.Count == 0)
            EnqueueQuery(0x21, BuildTriple(1, first, second));
        else
            EnqueueQuery(0x21, BuildTriple(0, first, (uint)next[0]));
    }

    private List<int> ItemIndexesInBank(uint bank)
    {
        IEnumerable<int> indexes = selectedLibrary switch
        {
            PianoLibraryId => snapshot.Pianos.Where(p => p.Bank == bank).Select(p => p.Index),
            ProgramLibraryId => snapshot.Programs.Where(p => p.Bank == bank).Select(p => p.Index),
            SynthLibraryId => snapshot.Synths.Where(s => s.Bank == bank).Select(s => s.Index),
            SongLibraryId => snapshot.Songs.Where(s => s.Bank == bank).Select(s => s.Index),
            SampLibraryId => bank == 0 ? snapshot.Samples.Select(s => s.Index) : Enumerable.Empty<int>(),
            _ => Enumerable.Empty<int>(),
        };
        return indexes.Distinct().OrderBy(i => i).ToList();
    }

    private void HandleRequestItemBasic(uint bank, uint item)
    {
        byte[]? payload = selectedLibrary switch
        {
            PianoLibraryId => BuildPianoItemData(bank, item),
            SampLibraryId => BuildSampleItemData(item),
            ProgramLibraryId => BuildProgramItemData(bank, item),
            SynthLibraryId => BuildSynthItemData(bank, item),
            SongLibraryId => BuildSongItemData(bank, item),
            _ => null,
        };
        EnqueueQuery(0x1f, payload ?? []);
    }

    private byte[]? BuildPianoItemData(uint bank, uint item)
    {
        var piano = snapshot.Pianos.FirstOrDefault(p => p.Bank == bank && p.Index == item);
        if (piano is null) return null;
        return BuildItemBasic(bank, item, piano.Name, "npno", piano.Version, 0xFFFF_FFFFu, (uint)piano.Size);
    }

    private byte[]? BuildSampleItemData(uint item)
    {
        var sample = snapshot.Samples.FirstOrDefault(s => s.Index == item);
        if (sample is null) return null;
        return BuildItemBasic(0, item, sample.Name, "nsmp", sample.Version, sample.CategoryCode, (uint)sample.Size);
    }

    private byte[]? BuildProgramItemData(uint bank, uint item)
    {
        var program = snapshot.Programs.FirstOrDefault(p => p.Bank == bank && p.Index == item);
        if (program is null) return null;
        return BuildItemBasic(bank, item, program.Name, "ns3f", program.Version, program.CategoryCode, ProgramDownloadBytes);
    }

    private byte[]? BuildSynthItemData(uint bank, uint item)
    {
        var synth = snapshot.Synths.FirstOrDefault(s => s.Bank == bank && s.Index == item);
        if (synth is null) return null;
        return BuildItemBasic(bank, item, synth.Name, "ns3y", synth.Version, synth.CategoryCode, 0);
    }

    private byte[]? BuildSongItemData(uint bank, uint item)
    {
        var song = snapshot.Songs.FirstOrDefault(s => s.Bank == bank && s.Index == item);
        if (song is null) return null;
        return BuildItemBasic(bank, item, song.Name, "ns3s", song.Version, 0, 0);
    }

    private void HandleRequestItemDetail(uint bank, uint item)
    {
        byte[] payload = [];
        if (selectedLibrary == ProgramLibraryId)
        {
            var program = snapshot.Programs.FirstOrDefault(p => p.Bank == bank && p.Index == item);
            if (program?.PianoA is { } pianoA && pianoA.Length is > 0 and < 256)
            {
                var nameBytes = Encoding.ASCII.GetBytes(pianoA);
                payload = new byte[33 + nameBytes.Length];
                WriteU32(payload, 4, bank);
                WriteU32(payload, 8, item);
                payload[16] = 1;  // Piano A active
                payload[32] = (byte)nameBytes.Length;
                nameBytes.CopyTo(payload, 33);
            }
        }
        else if (selectedLibrary == SongLibraryId)
        {
            var song = snapshot.Songs.FirstOrDefault(s => s.Bank == bank && s.Index == item);
            if (song is not null)
            {
                using var ms = new MemoryStream();
                ms.Write(new byte[16]);
                foreach (var name in song.Programs)
                {
                    if (name.Length is < 3 or > 127) continue;
                    var bytes = Encoding.ASCII.GetBytes(name);
                    ms.WriteByte((byte)bytes.Length);
                    ms.Write(bytes);
                    ms.WriteByte(0);
                }
                payload = ms.ToArray();
            }
        }
        EnqueueQuery(0x29, payload);
    }

    // ---------------------------------------------------------------- mutations (in memory)

    private void HandleDelete(uint bank, uint item)
    {
        switch (selectedLibrary)
        {
            case PianoLibraryId: snapshot.Pianos.RemoveAll(p => p.Bank == bank && p.Index == item); break;
            case SampLibraryId: snapshot.Samples.RemoveAll(s => s.Index == item); break;
            case ProgramLibraryId: snapshot.Programs.RemoveAll(p => p.Bank == bank && p.Index == item); break;
            case SynthLibraryId: snapshot.Synths.RemoveAll(s => s.Bank == bank && s.Index == item); break;
            case SongLibraryId: snapshot.Songs.RemoveAll(s => s.Bank == bank && s.Index == item); break;
        }

        EnqueueQuery(0x15, BuildTriple(0, bank, item));

        // Piano deletes make the real device clean flash: status strings, then the
        // flash-compaction notify that the host must ACK and poll.
        if (selectedLibrary == PianoLibraryId)
        {
            EnqueueReply(NordCommands.CmdStatus, 1, 6, Encoding.ASCII.GetBytes("Cleaning"));
            EnqueueReply(NordCommands.CmdStatus, 1, 7, [0]);
            EnqueueQuery(0x22, BuildQuad(1, 0, 0, 0));
        }
    }

    private void HandleSwap(uint bank1, uint item1, uint bank2, uint item2)
    {
        var a = snapshot.Programs.FirstOrDefault(p => p.Bank == bank1 && p.Index == item1);
        var b = snapshot.Programs.FirstOrDefault(p => p.Bank == bank2 && p.Index == item2);
        if (a is not null && b is not null)
        {
            (a.Name, b.Name) = (b.Name, a.Name);
            (a.CategoryCode, b.CategoryCode) = (b.CategoryCode, a.CategoryCode);
            (a.Version, b.Version) = (b.Version, a.Version);
            (a.PianoA, b.PianoA) = (b.PianoA, a.PianoA);
        }
        EnqueueQuery(0x1b, BuildTriple(0, 0, 0));
    }

    private void HandleEditItemOpen(uint bank, uint item, uint categoryCode)
    {
        var program = snapshot.Programs.FirstOrDefault(p => p.Bank == bank && p.Index == item);
        if (program is not null) program.CategoryCode = categoryCode;
        EnqueueQuery(0x34, BuildTriple(0, bank, item));
    }

    private void HandleWriteName(ReadOnlySpan<byte> payload)
    {
        var bank = ReadU32(payload, 0);
        var item = ReadU32(payload, 4);
        var length = (int)ReadU32(payload, 8);
        if (length >= 0 && 12 + length <= payload.Length)
        {
            var name = Encoding.ASCII.GetString(payload.Slice(12, length));
            var program = snapshot.Programs.FirstOrDefault(p => p.Bank == bank && p.Index == item);
            if (program is not null) program.Name = name;
        }
        EnqueueQuery(0x1d, BuildTriple(0, bank, item));
    }

    private void HandleRequestDownload(uint bank, uint item) =>
        EnqueueQuery(0x0d, BuildTriple(0, bank, item));

    private void HandleStartTransfer(uint bank, uint item, uint size)
    {
        if (size > 16_000) size = 16_000;
        var payload = new byte[20 + size];
        WriteU32(payload, 4, bank);
        WriteU32(payload, 8, item);
        WriteU32(payload, 12, 0);
        WriteU32(payload, 16, size);
        EnqueueQuery(0x13, payload);
    }

    private void HandleUploadMetadata(ReadOnlySpan<byte> payload)
    {
        var bank = ReadU32(payload, 0);
        var item = ReadU32(payload, 4);
        var size = ReadU32(payload, 8);
        var fileType = Encoding.ASCII.GetString(payload.Slice(12, 4));
        var category = ReadU32(payload, 20);
        var nameLen = (int)ReadU32(payload, 24);
        if (nameLen < 0 || 28 + nameLen > payload.Length) return;
        var name = Encoding.ASCII.GetString(payload.Slice(28, nameLen));

        switch (fileType)
        {
            case "ns3f":
            {
                var program = snapshot.Programs.FirstOrDefault(p => p.Bank == bank && p.Index == item);
                if (program is null)
                    snapshot.Programs.Add(new ProgramRow { Bank = bank, Index = (int)item, Name = name, CategoryCode = category, Version = "3.04" });
                else
                {
                    program.Name = name;
                    program.CategoryCode = category;
                }
                break;
            }
            case "npno":
            {
                snapshot.Pianos.RemoveAll(p => p.Bank == bank && p.Index == item);
                snapshot.Pianos.Add(new PianoRow { Bank = bank, Index = (int)item, Name = name, Size = size, Version = "6.30" });
                break;
            }
            case "nsmp":
            {
                snapshot.Samples.RemoveAll(s => s.Index == item);
                snapshot.Samples.Add(new SampleRow { Index = (int)item, Name = name, CategoryCode = category, Size = size, Version = "3.00" });
                break;
            }
        }

        EnqueueQuery(0x0b, BuildTriple(0, bank, item));
    }

    // ---------------------------------------------------------------- payload builders

    private static byte[] BuildItemBasic(uint bank, uint item, string name, string fileType, string version, uint category, uint dataSize)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var payload = new byte[36 + nameBytes.Length + 8];
        WriteU32(payload, 4, bank);
        WriteU32(payload, 8, item);
        WriteU32(payload, 12, dataSize);
        Encoding.ASCII.GetBytes(fileType).CopyTo(payload, 16);
        WriteU32(payload, 20, VersionRaw(version));
        WriteU32(payload, 28, category);
        WriteU32(payload, 32, (uint)nameBytes.Length);
        nameBytes.CopyTo(payload, 36);
        return payload;
    }

    private static byte[] BuildListPayload(uint libraryId, List<(string Name, uint Capacity)> entries)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[4]);  // reserved
        WriteU32(ms, libraryId);
        ms.WriteByte((byte)entries.Count);
        foreach (var (name, capacity) in entries)
        {
            var bytes = Encoding.ASCII.GetBytes(name);
            WriteU32(ms, (uint)bytes.Length);
            ms.Write(bytes);
            WriteU32(ms, capacity);
        }
        return ms.ToArray();
    }

    private static uint VersionRaw(string version)
    {
        var parts = version.Split('.');
        var major = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var minor = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        return (uint)(major * 100 + minor);
    }

    private static uint ReadU32(ReadOnlySpan<byte> span, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(span.Slice(offset, 4));

    private static void WriteU32(Span<byte> span, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), value);

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static byte[] BuildPair(uint a, uint b) => BuildQuad(a, b, 0, 0);

    private static byte[] BuildTriple(uint a, uint b, uint c) => BuildQuad(a, b, c, 0);

    private static byte[] BuildQuad(uint a, uint b, uint c, uint d)
    {
        var payload = new byte[16];
        WriteU32(payload, 0, a);
        WriteU32(payload, 4, b);
        WriteU32(payload, 8, c);
        WriteU32(payload, 12, d);
        return payload;
    }

    private void EnqueueQuery(uint param2, byte[] payload) =>
        EnqueueReply(NordCommands.CmdQuery, NordCommands.ParamQuery, param2, payload);

    private void EnqueueReply(uint command, uint param1, uint param2, byte[] payload) =>
        replies.Enqueue(MessageBuilder.Build(command, param1, param2, payload));

    private static Snapshot LoadSnapshot()
    {
        var assembly = typeof(SimulatedNordDevice).Assembly;
        using var stream = assembly.GetManifestResourceStream("NordSampleManager.Protocol.Simulation.snapshot.json")
            ?? throw new NordException(new NordError.DeviceNotFound("Embedded offline snapshot is missing."));
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return JsonSerializer.Deserialize<Snapshot>(stream, options)
            ?? throw new NordException(new NordError.ParseFailed("Offline snapshot is invalid."));
    }
}

internal sealed class Snapshot
{
    public List<string> PianoCategories { get; set; } = [];
    public List<PianoRow> Pianos { get; set; } = [];
    public List<ProgramRow> Programs { get; set; } = [];
    public List<SampleRow> Samples { get; set; } = [];
    public List<SynthRow> Synths { get; set; } = [];
    public List<SongRow> Songs { get; set; } = [];
    public uint SampFreeBlocks { get; set; }
}

internal sealed class PianoRow
{
    public uint Bank { get; set; }
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Version { get; set; } = "6.30";
    public long Size { get; set; }
}

internal sealed class ProgramRow
{
    public uint Bank { get; set; }
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public uint CategoryCode { get; set; }
    public string Version { get; set; } = "3.04";
    public string? PianoA { get; set; }
}

internal sealed class SampleRow
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public uint CategoryCode { get; set; }
    public string Version { get; set; } = "3.00";
    public long Size { get; set; }
}

internal sealed class SynthRow
{
    public uint Bank { get; set; }
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public uint CategoryCode { get; set; }
    public string Version { get; set; } = "3.00";
}

internal sealed class SongRow
{
    public uint Bank { get; set; }
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Version { get; set; } = "3.00";
    public List<string> Programs { get; set; } = [];
}
