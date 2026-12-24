using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gheychi.Core.Mms;

/// <summary>A whole multimedia message outside the phone's store.</summary>
/// <param name="Sender">Null for one sent from here.</param>
/// <param name="Box">The store's own box of the row (inbox, sent, failed...).</param>
public sealed record ArchivedMms(
    IReadOnlyList<string> Recipients,
    string? Sender,
    string? Subject,
    long DateMs,
    int Box,
    int SubId,
    bool Read,
    IReadOnlyList<MmsPart> Parts);

/// <summary>One message in one private file: the length of a JSON header, the header, then the bytes of the parts.</summary>
public static class MmsArchive
{
    /// <param name="Message">With its parts emptied: as JSON their bytes would take a third more.</param>
    /// <param name="PartLengths">The bytes of each part that follow the header.</param>
    internal sealed record Header(ArchivedMms Message, List<int> PartLengths);

    /// <summary>Throws when the file cannot be written; a file already there is then unchanged.</summary>
    public static void Write(string path, ArchivedMms message)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(
            new Header(
                message with { Parts = message.Parts.Select(p => p with { Data = [] }).ToList() },
                message.Parts.Select(p => p.Data.Length).ToList()),
            MmsJsonContext.Default.Header);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        try
        {
            using (var stream = File.Create(temp))
            {
                stream.Write(BitConverter.GetBytes(header.Length));
                stream.Write(header);
                foreach (var part in message.Parts)
                    stream.Write(part.Data);

                // The message is deleted from the phone's store right after this, so it has to survive a power loss.
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    /// <summary>Null for a file that is missing or damaged.</summary>
    public static ArchivedMms? Read(string path)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            var file = reader.BaseStream;
            var headerLength = reader.ReadInt32();
            if (headerLength > file.Length - file.Position)
                return null;

            var (message, lengths) = JsonSerializer.Deserialize(reader.ReadBytes(headerLength), MmsJsonContext.Default.Header)!;
            if (lengths.Count != message.Parts.Count || lengths.Sum(n => (long)n) != file.Length - file.Position)
                return null;

            return message with { Parts = message.Parts.Select((part, i) => part with { Data = reader.ReadBytes(lengths[i]) }).ToList() };
        }
        catch
        {
            return null;
        }
    }
}

// A null or missing value where the types allow none is a damaged file, not a message without recipients.
[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(MmsArchive.Header))]
[JsonSerializable(typeof(List<AttachmentItem>))]
internal sealed partial class MmsJsonContext : JsonSerializerContext;
