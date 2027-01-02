using System.Collections.Immutable;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Filled records of the worker link for <see cref="WorkerLinkTests"/> and <see cref="PageOnlyTests"/>. In
/// <see cref="State"/> and <see cref="Settings"/> no property has its default; the values include times below a
/// millisecond, map keys whose ordinal and culture order differ, model figures that are not sorted and texts that are
/// not ASCII.</summary>
internal static class LinkSamples
{
    public const string Sha = WatcherRig.ShaA;

    /// <summary>A body that is no UTF-8 (a lone continuation byte, an overlong form and a null byte).</summary>
    public static readonly byte[] RawBody = [0x7B, 0x80, 0xC0, 0xAF, 0x00, 0xFF, 0x7D];

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero).AddTicks(1234567);

    public static WorkerState State()
    {
        return new WorkerState
        {
            Status = Status(),
            Settings = Settings(),
            Ledger =
            [
                new LedgerEntry { StartedAt = At(1), EndedAt = At(2), CostUsd = 0.1 + 0.2 },
                new LedgerEntry { StartedAt = At(3), EndedAt = At(4), CostUsd = 1.5 },
            ],
            Roots = Roots(),
            ReviewsUnavailable = true,
            Devices = Devices(),
            FaceId = true,
            WaitingSetup = WaitingSetup(),
        };
    }

    public static DeviceState Devices()
    {
        return new DeviceState
        {
            Address = "https://mac.example.ts.net:8443",
            Unreadable = true,
            Devices = [new DeviceInfo { Name = "iPhone", RegisteredAt = At(5), Current = true }],
            RequestExpiresAt = At(6),
        };
    }

    public static DeviceChallenge Challenge()
    {
        return new DeviceChallenge
        {
            Challenge = "AAEC",
            Address = "https://mac.example.ts.net:8443",
            Host = "mac.example.ts.net",
            Machine = "studio",
            Registered = ["AwQF"],
        };
    }

    public static TapChallenge TapChallenge()
    {
        return new TapChallenge
        {
            Challenge = "AAEC",
            Address = "https://mac.example.ts.net:8443",
            Machine = new Guid("00112233-4455-6677-8899-aabbccddeeff"),
            Credentials = ["AwQF"],
        };
    }

    public static WaitingSetup WaitingSetup()
    {
        return new WaitingSetup
        {
            Address = "https://mac.example.ts.net:8443",
            Machine = new Guid("00112233-4455-6677-8899-aabbccddeeff"),
            Credentials = ["AwQF"],
        };
    }

    public static PrRequest Request()
    {
        return new PrRequest(RootKinds.Game, PrActions.Review, "Gamma", 7, Sha, Consent: true);
    }

    public static RootInfos Roots()
    {
        return new RootInfos
        {
            Claude = new FactoryInfo(["Alpha", "Ärger"], ["quality", "cheap"], "quality",
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["quality"] = "sonnet", ["cheap"] = null }),
            Game = new FactoryInfo(["Gamma"], ["cheap"], "cheap",
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["cheap"] = "haiku" }),
        };
    }

    public static Settings Settings()
    {
        return new Settings
        {
            Enabled = true,
            Roots = new RootsSettings
            {
                Claude = new RootSettings
                {
                    Path = "/roots/claude",
                    Projects = ["Alpha"],
                    ReviewerMode = "cheap",
                    AutoReviewTrusted = false,
                    AutoMergeTrusted = true,
                },
                Game = new RootSettings
                {
                    Path = "/roots/spiele-ä",
                    Projects = ["Gamma"],
                    ReviewerMode = "cheap",
                    AutoReviewTrusted = false,
                    AutoMergeTrusted = true,
                },
            },
            PollMinutes = 7,
            QuietMinutes = 11,
            MaxBudgetUsd = 3.3,
            BrakeFiveHourPercent = 61,
            BrakeSevenDayPercent = 81,
            BrakeFiveHourUsd = 6.7,
            BrakeSevenDayUsd = 26.1,
            BrakeRunsPerHour = 4,
            ClaudePath = "/bin/claude",
            PythonPath = "/bin/python",
            GitPath = "/bin/git",
            GhPath = "/bin/gh",
        };
    }

    private static Status Status()
    {
        return new Status
        {
            LastPoll = At(5),
            // Ordinal order puts upper case first; every culture puts "alpha" before "Zeta".
            RootPolls = Map(("alpha", At(6)), ("Zeta", At(7)), ("Émile", At(8))),
            Runs = Map(("game/alpha-2", Run()), ("game/Zeta-1", Run()), ("game/Gamma-7", Run())),
            Taps = Map(("game/alpha-2", Tap()), ("game/Zeta-1", Tap())),
            Prs = [Pr()],
            Skipped = [new SkipStatus { Root = RootKinds.Game, Project = "Kessa", Reason = SkipStatus.NoRemote }],
            Pick = new PickStatus
            {
                Root = RootKinds.Game,
                Project = "Gamma",
                Number = 7,
                HeadSha = Sha,
                At = At(9),
            },
            Brake = new BrakeStatus { Holding = true, Reason = TokenBrake.Reasons[0], Until = At(500) },
            Login = new LoginStatus
            {
                State = LoginStatus.Ok,
                CredentialExpiresAt = At(600),
                ExpiresSoon = true,
            },
            PlanUsage = new PlanUsage
            {
                FiveHour = new UsageWindow { Utilization = 0.123456789012345, ResetsAt = At(100) },
                SevenDay = new UsageWindow { Utilization = 1.0 / 3.0, ResetsAt = At(1000) },
                Limited = true,
                At = At(10),
            },
            UpdateLock = LockHolder.Run,
            LastError = new StatusError(StatusError.RunFailed, At(11)),
            RootErrors = Map(
                ("alpha", new StatusError(StatusError.PollFailed, At(12))),
                ("Zeta", new StatusError(StatusError.PollTimeout, At(13)))),
        };
    }

    private static PrStatus Pr()
    {
        return new PrStatus
        {
            Root = RootKinds.Game,
            Project = "Gamma",
            Number = 7,
            Title = "Größe <b>\"prüfen\"</b> \u65E5\u672C \U0001F697",
            Author = "émile",
            Url = "https://github.com/x/Gamma/pull/7",
            HeadSha = Sha,
            HeadSeenAt = At(14),
            Trusted = true,
            Request = PrActions.Merge,
            RequestUnused = true,
            RequestExpired = PrActions.Merge,
            Waiting = PrWaiting.Timeout,
            WaitingOn = "studio",
            Round = new RoundStatus
            {
                K = 2,
                HeadSha = Sha,
                Current = true,
                Clean = true,
                Tests = "pass",
                Mergeable = true,
                Commented = true,
                Reuse = new ReuseStatus { Reused = true, Reasons = ["geändert"] },
                NitsOnly = true,
                LowNitsOnly = true,
                Nits = 3,
            },
            BaseRefused = true,
            Stage = "review",
            Job = "12-thing",
            Release = true,
            Rework = new ReworkStatus { Job = "12-thing", Command = "/factory rework 12-thing --from-pr" },
            Ci = true,
        };
    }

    private static RunStatus Run()
    {
        return new RunStatus
        {
            Root = RootKinds.Game,
            HeadSha = Sha,
            StartedAt = At(15),
            Request = PrActions.Review,
            EndedAt = At(16),
            ExitCode = 3,
            Result = RunStatus.Error,
            CostUsd = 0.7,
            IsError = true,
            ModelUsage = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal)
            {
                ["sonnet"] = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["outputTokens"] = 5,
                    ["Zeta"] = 1.25,
                    ["inputTokens"] = 1e15,
                },
                ["Haiku"] = new Dictionary<string, double>(StringComparer.Ordinal) { ["inputTokens"] = 2 },
                ["alpha"] = new Dictionary<string, double>(StringComparer.Ordinal) { ["b"] = 2, ["a"] = 0.1 },
            },
            Failed = true,
            Retried = true,
            Reason = "kaputt: \u2028 naïve",
        };
    }

    private static TapStatus Tap()
    {
        return new TapStatus
        {
            Root = RootKinds.Game,
            Action = PrActions.Cancel,
            HeadSha = Sha,
            At = At(17),
            ExpiresAt = At(18),
            Taken = true,
        };
    }

    private static DateTimeOffset At(int minutes)
    {
        return Start.AddMinutes(minutes);
    }

    private static ImmutableSortedDictionary<string, T> Map<T>(params (string Key, T Value)[] items)
    {
        return items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
    }
}
