using System.Buffers.Binary;
using System.Text;

namespace Moonlace.GameData.Parsing;

public sealed class PapParseException(string message) : Exception(message);

/// <summary>
/// Minimal reader/patcher for .pap animation containers. Only the clip names
/// are touched, the havok payload is never modified. Layout (verified against
/// Dawntrail files):
///
///   0x00  char[4] "pap "  magic
///   0x04  u32  version (0x00020001)
///   0x08  u16  animation count
///   0x0a  u16  model id (informational; mods ship mismatching ones freely)
///   0x0c  u16  model type
///   0x0e  u32  info offset → count × 40-byte entries
///   0x12  u32  havok offset
///   0x16  u32  footer offset → count × embedded timelines, 4-byte aligned
///
/// Each info entry is a NUL-padded char[32] name followed by 8 bytes of
/// index/flag data. A clip's name lives in two places that have to agree: the
/// info entry, which the emote's own .tmb looks up, and the clip's embedded
/// timeline ("TMLB"), whose C009 entry looks the motion up by the same name.
/// When they differ the timeline still runs, so the facial expression changes
/// but the body does not move.
/// </summary>
public static class PapAnimations
{
    private const int HeaderSize = 0x1a;
    private const int EntrySize = 40;
    private const int NameSize = 32;
    private const int TimelineHeaderSize = 12;

    public static bool LooksLikePap(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && data[0] == 'p' && data[1] == 'a' && data[2] == 'p' && data[3] == ' ';

    /// <summary>The names of the animations the container holds, in entry order.</summary>
    public static IReadOnlyList<string> ReadNames(byte[] data)
    {
        var (count, infoOffset) = ReadHeader(data);
        var names = new string[count];
        for (var i = 0; i < count; i++)
            names[i] = ReadName(data, infoOffset + i * EntrySize);
        return names;
    }

    /// <summary>
    /// Returns a copy with each animation name replaced by
    /// <paramref name="rename"/>'s answer (null keeps the name), in the info
    /// entries and the embedded timelines alike. Returns the input array
    /// unchanged when nothing renames.
    /// </summary>
    public static byte[] RenameAnimations(byte[] data, Func<string, string?> rename)
    {
        var (count, infoOffset) = ReadHeader(data);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? patched = null;
        for (var i = 0; i < count; i++)
        {
            var offset = infoOffset + i * EntrySize;
            var name = ReadName(data, offset);
            var renamed = rename(name);
            if (renamed is null || renamed == name)
                continue;
            if (Encoding.ASCII.GetByteCount(renamed) >= NameSize)
                throw new PapParseException($"Animation name \"{renamed}\" does not fit the 31-character pap name field.");

            patched ??= (byte[])data.Clone();
            Array.Clear(patched, offset, NameSize);
            Encoding.ASCII.GetBytes(renamed, patched.AsSpan(offset, NameSize - 1));
            renames[name] = renamed;
        }

        return patched is null ? data : RenameInTimelines(patched, count, renames);
    }

    /// <summary>Rebuilds the footer, where every clip has one timeline that plays it by name.</summary>
    private static byte[] RenameInTimelines(byte[] data, int count, Dictionary<string, string> renames)
    {
        var footer = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x16)));
        if (footer < HeaderSize || footer > data.Length)
            throw new PapParseException("Truncated .pap: the embedded timelines fall outside the file.");

        using var output = new MemoryStream(data.Length + count * NameSize);
        output.Write(data, 0, footer);
        var offset = footer;
        for (var i = 0; i < count; i++)
        {
            offset = footer + Align4(offset - footer);
            while (output.Length < footer + Align4((int)output.Length - footer))
                output.WriteByte(0);

            if (offset + TimelineHeaderSize > data.Length || !data.AsSpan(offset, 4).SequenceEqual("TMLB"u8))
                throw new PapParseException("The .pap has no embedded timeline for one of its animations.");
            var size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4));
            if (size < TimelineHeaderSize || size > data.Length - offset)
                throw new PapParseException("Truncated .pap: an embedded timeline falls outside the file.");

            output.Write(RenameInTimeline(data.AsSpan(offset, size).ToArray(), renames));
            offset += size;
        }

        output.Write(data, offset, data.Length - offset);
        return output.ToArray();
    }

    /// <summary>
    /// Points a timeline's clip references at their new names. The names are
    /// appended to the string table at the timeline's end, so nothing else in
    /// it moves and every other relative offset stays valid.
    /// </summary>
    private static byte[] RenameInTimeline(byte[] timeline, Dictionary<string, string> renames)
    {
        var size = timeline.Length;
        var entryCount = BinaryPrimitives.ReadInt32LittleEndian(timeline.AsSpan(8));
        var appended = new List<byte>();
        var appendedAt = new Dictionary<string, int>(StringComparer.Ordinal);

        var entry = TimelineHeaderSize;
        for (var i = 0; i < entryCount; i++)
        {
            var entrySize = entry + 8 <= size ? BinaryPrimitives.ReadInt32LittleEndian(timeline.AsSpan(entry + 4)) : 0;
            if (entrySize < 8 || entrySize > size - entry)
                throw new PapParseException("An embedded timeline of the .pap is damaged.");

            // C009 plays a motion of this pap, C010 an additional animation
            // (another clip of this pap, or a shared facial expression).
            var magic = timeline.AsSpan(entry, 4);
            var field = magic.SequenceEqual("C009"u8) ? 0x14 : magic.SequenceEqual("C010"u8) ? 0x20 : -1;
            if (field >= 0 && field + 4 <= entrySize)
            {
                var origin = entry + 8; // string offsets count from behind the entry's magic and size
                var target = (long)origin + BinaryPrimitives.ReadInt32LittleEndian(timeline.AsSpan(entry + field));
                if (target >= TimelineHeaderSize && target < size
                    && renames.TryGetValue(ReadString(timeline, (int)target), out var renamed))
                {
                    if (!appendedAt.TryGetValue(renamed, out var position))
                    {
                        position = appendedAt[renamed] = size + appended.Count;
                        appended.AddRange(Encoding.ASCII.GetBytes(renamed + '\0'));
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(timeline.AsSpan(entry + field), position - origin);
                }
            }

            entry += entrySize;
        }

        BinaryPrimitives.WriteInt32LittleEndian(timeline.AsSpan(4), size + appended.Count);
        return [.. timeline, .. appended];
    }

    private static int Align4(int length) => (length + 3) & ~3;

    private static string ReadString(byte[] data, int offset)
    {
        var tail = data.AsSpan(offset);
        var end = tail.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? tail : tail[..end]);
    }

    private static (int Count, int InfoOffset) ReadHeader(byte[] data)
    {
        if (!LooksLikePap(data))
            throw new PapParseException("Not a .pap animation container (bad magic).");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x08));
        var infoOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x0e)));
        if (infoOffset < HeaderSize || infoOffset + (long)count * EntrySize > data.Length)
            throw new PapParseException("Truncated .pap: the animation info entries fall outside the file.");
        return (count, infoOffset);
    }

    private static string ReadName(byte[] data, int offset)
    {
        var field = data.AsSpan(offset, NameSize);
        var end = field.IndexOf((byte)0);
        return Encoding.ASCII.GetString(field[..(end < 0 ? NameSize : end)]);
    }
}
