using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ultax;

internal static partial class SelfTest
{
    private static async Task CheckUpdates()
    {
        byte[] payload = [1, 2, 3];
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var fixture = new UpdateRelease(new Version(0, 1, 5), payload.Length, sha);
        byte[] Metadata(string tag = "v0.1.5", bool draft = false, bool prerelease = false,
            string? url = null, string? digest = null) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                tag_name = tag, draft, prerelease,
                assets = new[] { new { state = "uploaded", name = fixture.Archive, size = fixture.Bytes,
                    browser_download_url = url ?? fixture.Url, digest = digest ?? "sha256:" + sha } }
            });
        var release = UpdateRelease.Parse(Metadata());
        Verify(release == fixture && release.NewerThan("0.1.4") && release.NewerThan("0.1.5-dev.1+1234") &&
            !release.NewerThan("0.1.5") && !release.NewerThan("0.1.10") && !release.NewerThan("0.2.0-dev.1"),
            "stable update replaces matching preview without downgrading");
        foreach (var invalid in new[] { Metadata("v0.1.5-dev.2"), Metadata("v00.1.5"), Metadata(draft: true),
                     Metadata(prerelease: true), Metadata(url: "https://example.org/a.zip"), Metadata(digest: "sha256:abc") })
        {
            try { UpdateRelease.Parse(invalid); throw new InvalidOperationException("Invalid update accepted"); }
            catch (InvalidDataException) { }
        }
        Verify(UpdateRelease.IsAssetHost(new("https://release-assets.githubusercontent.com/data")) &&
            !UpdateRelease.IsAssetHost(new("http://release-assets.githubusercontent.com/data")) &&
            !UpdateRelease.IsAssetHost(new("https://release-assets.githubusercontent.com.example.org/data")),
            "update rejects draft, prerelease, unexpected asset, invalid hash and foreign redirects");
        using var input = new MemoryStream(payload);
        await release.Verify(input, CancellationToken.None);
        payload[0] ^= 1;
        try { await release.Verify(input, CancellationToken.None); throw new InvalidOperationException("Changed download"); }
        catch (InvalidDataException) { }
        Verify(input.Position == input.Length, "changed package rejected before extraction");

        var temp = Directory.CreateTempSubdirectory("ULTAX-update-test-");
        try
        {
            string folder = Path.Combine(temp.FullName, "app");
            using var archive = new MemoryStream();
            void Pack(params string[] files)
            {
                archive.SetLength(0);
                archive.Position = 0;
                using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
                    foreach (string file in files)
                        using (var output = zip.CreateEntry(file).Open()) output.Write(payload);
                archive.Position = 0;
            }
            foreach (string name in new[] { "ULTAXKVM/../outside", "C:/invalid", "ULTAXKVM/part:stream",
                         "ULTAXKVM/path\\file", "ULTAXKVM/nul.txt", "ULTAXKVM//file" })
            {
                Pack(name);
                try { UpdatePackage.Unpack(archive, folder, CancellationToken.None); throw new InvalidOperationException(name); }
                catch (InvalidDataException) { }
            }
            Verify(!Directory.EnumerateFileSystemEntries(temp.FullName).Any(), "update rejects paths outside the release folder");
            Pack("ULTAXKVM/docs/test.txt");
            UpdatePackage.Unpack(archive, folder, CancellationToken.None);
            Verify(File.ReadAllBytes(Path.Combine(folder, "docs", "test.txt")).SequenceEqual(payload),
                "portable ZIP preserves directories and bytes");
            var settings = Path.Combine(temp.FullName, "settings.json");
            var prefs = new Profiles();
            Verify(!prefs.AutoUpdate, "updates are opt-in");
            prefs.AutoUpdate = true;
            prefs.Save(settings);
            Verify(Profiles.Load(settings).AutoUpdate, "update choice persists across profiles");
        }
        finally { temp.Delete(true); }
    }
}
