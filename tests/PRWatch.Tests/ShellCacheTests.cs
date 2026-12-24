using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PRWatch.Tests;

/// <summary>
/// Pins the service worker's CacheVersion to the content of the shell files it caches. When a shell file changes,
/// this test fails until CacheVersion in room.js is bumped and the pair below is updated.
/// </summary>
public sealed class ShellCacheTests
{
    // Update both together: bump CacheVersion in room.js, then paste the hash the failing test prints.
    private const string PinnedVersion = "v11";
    private const string PinnedHash = "9562744aa527ae35c07aa8a2f0ccf933fbedebf4b9782e501577745e5dc8dfea";

    private static readonly string[] RoomKitServed = { "/app.css", "/token.js" };

    private static readonly Regex VersionLine = new("^const CacheVersion = \"([^\"]+)\";$", RegexOptions.Multiline);

    [Fact]
    public void ShellFilesMatchTheCacheVersionTheyWerePinnedWith()
    {
        string worker = RepoFiles.Read("src/PRWatch/wwwroot/room.js");
        Match version = VersionLine.Match(worker);
        Assert.True(version.Success);

        string hash = ShellHash(worker);

        if (version.Groups[1].Value == PinnedVersion)
        {
            Assert.True(
                hash == PinnedHash,
                $"A shell file changed but CacheVersion is still \"{PinnedVersion}\". Bump it in room.js, then set PinnedVersion to the new value and PinnedHash to \"{hash}\".");
        }
        else
        {
            Assert.Fail($"CacheVersion is \"{version.Groups[1].Value}\" but the pin is \"{PinnedVersion}\". Set PinnedVersion and PinnedHash to \"{hash}\".");
        }
    }

    private static string ShellHash(string worker)
    {
        Match list = Regex.Match(worker, @"const Shell = \[(.*?)\];", RegexOptions.Singleline);
        Assert.True(list.Success);
        List<string> paths = Regex.Matches(list.Groups[1].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("/room.js", paths);

        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in paths.Order(StringComparer.Ordinal))
        {
            string name = path == "/" ? "/index.html" : path;
            string relative = "src/PRWatch/wwwroot" + name;
            byte[] content;
            if (!File.Exists(RepoFiles.PathOf(relative)))
            {
                // Only files RoomKit serves (pinned by its version) may be missing from wwwroot.
                Assert.Contains(path, RoomKitServed);
                content = Array.Empty<byte>();
            }
            else if (name == "/room.js")
            {
                content = Encoding.UTF8.GetBytes(VersionLine.Replace(worker, "const CacheVersion = \"\";"));
            }
            else if (name.EndsWith(".png", StringComparison.Ordinal))
            {
                content = File.ReadAllBytes(RepoFiles.PathOf(relative));
            }
            else
            {
                content = Encoding.UTF8.GetBytes(RepoFiles.Read(relative));
            }

            sha.AppendData(Encoding.UTF8.GetBytes(path + "\n" + content.Length + "\n"));
            sha.AppendData(content);
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}
