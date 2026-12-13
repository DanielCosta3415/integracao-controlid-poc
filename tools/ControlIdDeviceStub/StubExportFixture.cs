using System.IO.Compression;
using System.Text;

internal static class StubExportFixture
{
    public static byte[] Zip { get; } = CreateZip();

    private static byte[] CreateZip()
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "users.csv", "id\n1\n");
            WriteEntry(archive, "cards.csv", "id,user_id\n1,1\n");
        }

        return output.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string contents)
    {
        var entry = archive.CreateEntry(name);
        entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(contents));
    }
}
