using System.Collections.Immutable;
using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>A worker that isn't there: it reports <see cref="Marker"/> in its state and records its taps.</summary>
internal sealed class MarkedWorker : IWorkerLink
{
    /// <summary>A project name that is nowhere else.</summary>
    public const string Marker = "MarkedProject";

    private int asked;

    private int taps;

    /// <summary>How often the state was asked for.</summary>
    public int Asked => Volatile.Read(ref asked);

    public int Taps => Volatile.Read(ref taps);

    public Task<WorkerState> GetStateAsync()
    {
        Interlocked.Increment(ref asked);
        WorkerState state = LinkSamples.State();
        PrStatus pr = state.Status.Prs[0] with { Project = Marker };
        return Task.FromResult(state with { Status = state.Status with { Prs = [pr] } });
    }

    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
    {
        Interlocked.Increment(ref taps);
        return Task.FromResult(new RequestAnswer { Error = RequestErrors.Stale });
    }

    public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
    {
        Interlocked.Increment(ref taps);
        return Task.FromResult(new DeviceAnswer { Error = DeviceErrors.SaveFailed });
    }

    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
    {
        Interlocked.Increment(ref taps);
        return Task.FromResult(new SettingsAnswer { Error = SettingsErrors.SaveFailed });
    }
}

/// <summary>What the tests of a worker on another machine share.</summary>
internal static class RemoteSamples
{
    private const int FifoMode = 384;

    /// <summary>The ways a file of the data folder, or the folder itself, can be unusable.</summary>
    public static readonly string[] BadEntries =
        ["broken", "too long", "link", "dangling link", "fifo", "folder", "wrong mode", "linked data folder",
            "group-readable data folder"];

    /// <summary>Codes 00000001, 00000002, … and challenges that differ from each other.</summary>
    public static RemoteRandom Random()
    {
        int codes = 0;
        int challenges = 0;
        return new RemoteRandom
        {
            Challenge = () =>
            {
                byte[] bytes = new byte[RemoteProtocol.ChallengeBytes];
                BitConverter.TryWriteBytes(bytes, Interlocked.Increment(ref challenges));
                return bytes;
            },
            Code = () => Interlocked.Increment(ref codes).ToString("D8", CultureInfo.InvariantCulture),
        };
    }

    public static string NewFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-remote-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        SetMode(folder, 448);
        return folder;
    }

    /// <summary>Sets a mode such as 384 (<c>0600</c>) or 448 (<c>0700</c>).</summary>
    public static void SetMode(string path, int mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
    }

    public static int Mode(string path)
    {
        return OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(path);
    }

    /// <summary>Makes the good file <paramref name="name"/> in <paramref name="folder"/> (and the folder) bad in one of the
    /// ways of <see cref="BadEntries"/>.</summary>
    public static void Spoil(string folder, string name, string how)
    {
        string file = Path.Combine(folder, name);
        string aside = folder + "-aside";
        switch (how)
        {
            case "broken":
                File.WriteAllText(file, "{");
                break;
            case "too long":
                File.AppendAllText(file, new string(' ', 70_000));
                break;
            case "link":
                File.Move(file, aside);
                File.CreateSymbolicLink(file, aside);
                break;
            case "dangling link":
                File.Delete(file);
                File.CreateSymbolicLink(file, aside);
                break;
            case "fifo":
                File.Delete(file);
                Assert.Equal(0, Mkfifo(file, FifoMode));
                break;
            case "folder":
                File.Delete(file);
                Directory.CreateDirectory(file);
                break;
            case "wrong mode":
                SetMode(file, 416);
                break;
            case "linked data folder":
                Directory.Move(folder, aside);
                Directory.CreateSymbolicLink(folder, aside);
                break;
            case "group-readable data folder":
                SetMode(folder, 488);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    /// <summary>Deletes a <see cref="NewFolder"/> and what <see cref="Spoil"/> put beside it.</summary>
    public static void Delete(string folder)
    {
        string aside = folder + "-aside";
        if (new DirectoryInfo(folder).LinkTarget is not null)
        {
            Directory.Delete(folder);
        }
        else if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        File.Delete(File.Exists(aside) ? aside : aside + "-none");
        if (Directory.Exists(aside))
        {
            Directory.Delete(aside, recursive: true);
        }
    }

    public static KnownWorker Known(ECDsa key, string name)
    {
        return new KnownWorker { Key = RemoteKeys.PublicText(key), Name = name };
    }

    public static void SaveKnown(string folder, params KnownWorker[] workers)
    {
        Assert.True(new KnownWorkersFile(folder).Save([.. workers]));
    }

    /// <summary>Answers the page server's calls on <paramref name="socket"/> from <paramref name="worker"/> until the
    /// connection ends.</summary>
    public static async Task AnswerAsync(WebSocket socket, IWorkerLink worker)
    {
        try
        {
            while (await LinkSocket.ReadAsync<LinkCall>(socket, CancellationToken.None) is { } call)
            {
                LinkAnswer answer = call.Request is { } request
                    ? new LinkAnswer { Id = call.Id, Request = await worker.SubmitRequestAsync(request) }
                    : call.Settings is { } settings
                        ? new LinkAnswer { Id = call.Id, Settings = await worker.ChangeSettingsAsync(settings) }
                        : call.Device is { } device
                            ? new LinkAnswer { Id = call.Id, Device = await worker.RegisterDeviceAsync(device) }
                            : new LinkAnswer { Id = call.Id, State = await worker.GetStateAsync() };
                await LinkSocket.SendAsync(socket, answer, CancellationToken.None);
            }
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            // The connection ended.
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
