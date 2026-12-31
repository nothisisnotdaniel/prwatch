using System.Security.Cryptography;
using System.Text.Json;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The worker's end of <see cref="IWorkerLink"/>: it reads the stores, the update lock and the roots at each
/// call, and makes every check of a command itself, whatever the page checked.</summary>
internal sealed class WorkerLink : ITapLink
{
    private readonly SettingsStore settings;

    private readonly StatusStore status;

    private readonly UsageLedger ledger;

    private readonly UpdateLock updateLock;

    private readonly Watcher watcher;

    private readonly TimeProvider time;

    private readonly DeviceRequests devices;

    private readonly HostSystem system;

    /// <summary>Test-only: called right before a tap asks for <see cref="Watcher.RequestGate"/>. Null in
    /// production.</summary>
    internal Action? BeforeStore { get; set; }

    public WorkerLink(SettingsStore settings, StatusStore status, UsageLedger ledger, UpdateLock updateLock,
        Watcher watcher, TimeProvider time, DeviceRequests devices, HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(updateLock);
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(devices);
        this.settings = settings;
        this.status = status;
        this.ledger = ledger;
        this.updateLock = updateLock;
        this.watcher = watcher;
        this.time = time;
        this.devices = devices;
        this.system = system ?? HostSystem.Current;
    }

    public Task<WorkerState> GetStateAsync()
    {
        Settings current = settings.Current;
        Status stored = status.Current;
        DateTimeOffset now = time.GetUtcNow();
        return Task.FromResult(new WorkerState
        {
            Status = stored with
            {
                UpdateLock = updateLock.Holder(),
                Prs = [.. stored.Prs.Select(pr => pr with { RequestExpired = PrRules.ExpiredTap(stored, pr, now) })],
            },
            Settings = current,
            Ledger = ledger.Entries,
            Roots = ReadRoots(current),
            ReviewsUnavailable = !system.HasReviews,
            Devices = system.IsWindows ? null : devices.State(),
            FaceId = !system.IsWindows && devices.Taps.IsNeeded(),
        });
    }

    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
    {
        return SubmitRequestAsync(command, TapOrigin.Remote);
    }

    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command, TapOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Task.FromResult(Submit(command, origin));
    }

    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
    {
        return ChangeSettingsAsync(command, TapOrigin.Remote);
    }

    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command, TapOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Task.FromResult(Change(command, origin));
    }

    public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Task.FromResult(system.IsWindows
            ? new DeviceAnswer { Error = DeviceErrors.NotOnWindows }
            : devices.Answer(command));
    }

    /// <summary>Checks the body (<c>invalid_request</c>, also for a missing or unknown <c>root</c>, a root without a
    /// valid path, or a project outside that root's list), refuses a root whose argv is not pinned
    /// (<c>root_not_ready</c>; both kinds of the table are pinned, so only a future row gets it), checks the tap's
    /// signature when it needs or has one (<see cref="TapChecks.Refusal"/>), finds the PR among that root's PRs of the
    /// last poll (<c>unknown_pr</c>) with the head the user saw (<c>stale_request</c>) and a base PRWatch reviews
    /// (<c>base_refused</c>, a cancel needs none), reads the signing key for a tap that needs one
    /// (<c>key_not_private</c>, <c>key_invalid</c>; <see cref="RequestSigner"/>), writes the request file under that
    /// root only (<c>write_failed</c>), sets the PR's <c>request</c> and its tap (<c>taps</c>, at the clock's time) in
    /// the status and, while <c>enabled</c> is on, has the watcher poll at once.</summary>
    private RequestAnswer Submit(RequestCommand command, TapOrigin origin)
    {
        if (!system.HasReviews)
        {
            return Refused(RequestErrors.NotOnWindows);
        }

        Settings current = settings.Current;
        PrRequest? request = RequestWriter.Parse(command.Action, command.Body, kind =>
            current.Root(kind).Path is { } path && SettingsRules.IsFactoryRoot(path)
                ? FactoryInfoReader.Read(path).Projects
                : null, out TapFaceId? faceId);
        if (request is null || current.Root(request.Root).Path is not { } root)
        {
            return Refused(RequestErrors.Invalid);
        }

        if (!RootKinds.IsReady(request.Root))
        {
            return Refused(RequestErrors.RootNotReady);
        }

        if (devices.Taps.Refusal(request, faceId, origin) is { } unsigned)
        {
            return Refused(unsigned);
        }

        PrStatus? pr = status.Current.Prs.FirstOrDefault(item => IsFor(item, request));
        if (pr is null)
        {
            return Refused(RequestErrors.UnknownPr);
        }

        if (pr.HeadSha != request.HeadSha)
        {
            return Refused(RequestErrors.Stale);
        }

        if (pr.BaseRefused && request.Action != RequestWriter.Cancel)
        {
            return Refused(RequestErrors.BaseRefused);
        }

        PrivateKeyRead read = PrivateKeyRead.Missing;
        byte[] key = [];
        if (RequestSigner.Covers(request))
        {
            read = RequestSigner.ReadKey(root, out key);
        }

        try
        {
            string? refusal = read switch
            {
                PrivateKeyRead.Missing or PrivateKeyRead.Read => null,
                PrivateKeyRead.NotPrivate => RequestErrors.KeyNotPrivate,
                _ => RequestErrors.KeyInvalid,
            };
            if (refusal is not null)
            {
                return Refused(refusal);
            }

            if (!Store(root, request, read == PrivateKeyRead.Read ? key : null))
            {
                return Refused(RequestErrors.WriteFailed);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        if (settings.Current.Enabled)
        {
            watcher.PollSoon();
        }

        return new RequestAnswer { Accepted = request };
    }

    /// <summary>Writes the request file, signed when there is a <paramref name="key"/>, and records the tap; false when
    /// the file can't be written. The file and the stored tap share one clock read, and the watcher removes no request
    /// file meanwhile (<see cref="Watcher.RequestGate"/>).</summary>
    private bool Store(string root, PrRequest request, byte[]? key)
    {
        BeforeStore?.Invoke();
        lock (watcher.RequestGate)
        {
            DateTimeOffset tappedAt = time.GetUtcNow();
            byte[] bytes = key is null
                ? RequestWriter.FileBytes(request)
                : RequestSigner.SignedFile(key, request, tappedAt);
            if (!RequestWriter.Write(root, request, bytes))
            {
                return false;
            }

            watcher.NoteRequest(request);
            RecordTap(request, tappedAt, key is null ? null : tappedAt + RequestWriter.SignedLifetime);
            return true;
        }
    }

    private void RecordTap(PrRequest request, DateTimeOffset tappedAt, DateTimeOffset? expiresAt)
    {
        status.Update(previous => previous with
        {
            Prs = [.. previous.Prs.Select(item =>
                IsFor(item, request) && item.HeadSha == request.HeadSha
                    ? item with { Request = request.Action, RequestUnused = false }
                    : item)],
            Taps = previous.Taps.SetItem(
                PrRules.RunKey(request.Root, request.Project, request.Number),
                new TapStatus
                {
                    Root = request.Root,
                    Action = request.Action,
                    HeadSha = request.HeadSha,
                    At = tappedAt,
                    ExpiresAt = expiresAt,
                }),
        });
    }

    /// <summary>Checks and saves the settings in the body (<c>invalid_settings</c> with the invalid fields, none for a
    /// body that is too large or has the wrong form; <c>save_failed</c>) and resets the login state. First the
    /// signature: needed from every page once a device was registered (<see cref="TapChecks.SettingsRefusal"/>), but
    /// for the switch-off of "Turn all off" from a remote page server (<see cref="SettingsCommand.AllOff"/>). Without
    /// one a remote page server may only switch PRWatch off (<c>remote_settings</c>), and no page may name a path,
    /// signed or not (<c>paths_only_on_machine</c>). On Windows no signature is looked at.</summary>
    private SettingsAnswer Change(SettingsCommand command, TapOrigin origin)
    {
        bool isLimited = origin != TapOrigin.Local;
        if (command.Body.Length > SettingsCommand.MaxBodyBytes)
        {
            return Unreadable(isLimited);
        }

        SettingsChange change;
        try
        {
            byte[] bytes = command.Body;
            if (!system.IsWindows)
            {
                if (SettingsBody.Read(bytes) is not { } read || (command.AllOff && !read.IsSwitchOff))
                {
                    return new SettingsAnswer { Error = SettingsErrors.Invalid };
                }

                bool isAllOff = command.AllOff && origin == TapOrigin.Remote;
                if (!isAllOff && devices.Taps.SettingsRefusal(read.Change, read.FaceId) is { } refusal)
                {
                    return new SettingsAnswer { Error = refusal };
                }

                bytes = read.Change;
                isLimited &= read.FaceId is null;
            }

            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement body = document.RootElement;
            if (isLimited && !SettingsRules.IsSwitchOff(body))
            {
                return new SettingsAnswer { Error = SettingsErrors.RemoteSettings };
            }

            if (SettingsRules.NamesPath(body, system))
            {
                return new SettingsAnswer { Error = SettingsErrors.PathsOnlyOnMachine };
            }

            change = settings.Change(body);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a name or text that is no valid UTF-16 ("\ud800").
            return Unreadable(isLimited);
        }

        if (change.SaveFailed)
        {
            return new SettingsAnswer { Error = SettingsErrors.SaveFailed };
        }

        if (change.Saved is null)
        {
            return new SettingsAnswer { Error = SettingsErrors.Invalid, Fields = change.Fields };
        }

        status.ResetLogin();
        return new SettingsAnswer { Saved = change.Saved, Roots = ReadRoots(change.Saved) };
    }

    /// <summary>The answer to a body that can't be read; a page server that may only switch PRWatch off gets that
    /// code.</summary>
    private static SettingsAnswer Unreadable(bool isLimited)
    {
        return new SettingsAnswer { Error = isLimited ? SettingsErrors.RemoteSettings : SettingsErrors.Invalid };
    }

    private static RequestAnswer Refused(string code)
    {
        return new RequestAnswer { Error = code };
    }

    /// <summary>True when <paramref name="pr"/> is the request's PR: the same root, project and number.</summary>
    private static bool IsFor(PrStatus pr, PrRequest request)
    {
        return pr.Root == request.Root && pr.Project == request.Project && pr.Number == request.Number;
    }

    private RootInfos ReadRoots(Settings settings)
    {
        return new RootInfos
        {
            Claude = FactoryInfoReader.Read(settings.Root(RootKinds.Claude).Path),
            Game = system.Watches(RootKinds.Game)
                ? FactoryInfoReader.Read(settings.Root(RootKinds.Game).Path)
                : FactoryInfo.Empty,
        };
    }
}
