"use strict";

// PRWatch's page: the worker's connection when it runs on another machine, the Limits panel, the status bar, the on/off
// switch, the open PRs per root and project with their taps, the settings (the shared ones and a section per root kind)
// and the Updates block. With several paired machines each has its own block with all of these but the settings
// (docs/several-workers.md).
// Every message is a fixed text from the maps below: never server, PR or exception text. PR text is set through
// textContent only.

const StatusRoute = "/api/status";
const PrsRoute = "/api/prs";
const SettingsRoute = "/api/settings";
const ReviewRoute = "/api/prs/review";
const MergeRoute = "/api/prs/merge";
const CancelRoute = "/api/prs/cancel";
const ChallengeRoute = "/api/prs/challenge";
// The taps that the page server keeps for a worker that is away (docs/waiting-taps.md), read-only.
const WaitingTapsRoute = "/api/waiting-taps";
const LimitsRoute = "/api/limits";
// RoomKit's update routes (GET the settings, POST a change; RoomKit alone writes settings.json) and PRWatch's
// read-only route for the updater's last result and last check.
const UpdateRoute = "/api/update";
const UpdateSettingsRoute = "/api/update/settings";
const UpdateResultRoute = "/api/update-result";
// The paired machines, which of them are connected, and the pairing that runs.
const ConnectionRoute = "/api/connection";
// Turns every machine off, and removes one from the paired ones.
const AllOffRoute = "/api/workers/off";
const RemoveWorkerRoute = "/api/workers/remove";

const DevicesRoute = "/api/devices";
const StartDeviceRoute = "/api/devices/start";
const RegisterDeviceRoute = "/api/devices/register";

// Status and PRs reload this often while the page is visible.
const RefreshSeconds = 30;

// An armed Consent, Merge, Remove or "Turn all off" button stays armed this long after the first tap; a refresh does
// not reset it.
const ArmSeconds = 5;

const PullUrl = /^https:\/\/github\.com\/[^/]+\/[^/]+\/pull\/[0-9]+$/;
const Sha = /^[0-9a-f]{40}$/;
const MaxTitle = 200;
const MaxAuthor = 100;
const MaxReason = 300;
const ShortSha = 7;

// job.py's JOB_ID, matched in full: the only job ids the page shows or puts in a rework command.
const JobId = /^[0-9]{3,}-[a-z0-9]+(?:-[a-z0-9]+){0,4}(?:\.[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15})?$/;
const MaxReuseReasons = 5;
const MaxNits = 20;

// The fixed forms of a worker's name and a pairing code (RemoteForms on the server); nothing else is shown.
const WorkerName = /^[A-Za-z0-9._ -]{1,40}$/;
const PairingCode = /^[0-9]{8}$/;

// The form of the page's address that a machine names; an origin, with a port only when it isn't 443.
const PageAddress = /^https:\/\/[a-z0-9.-]{1,253}(:[0-9]{1,5})?$/;

// A paired machine's id; nothing else gets into a request's address.
const WorkerId = /^[0-9a-f]{64}$/;
const ShortWorkerId = 6;

// The root kinds of PRWatch's fixed table, in its order, with the label each PR row and settings section shows.
const RootKinds = ["claude", "game"];
const RootLabels = {
  claude: "Claude",
  game: "Game",
};

const Texts = {
  sent: "Sent",
  pathNotSet: "not set",
  loading: "Loading…",
  unreachable: "Can't reach PRWatch.",
  workerNotRunning: "The review worker isn't running. PRWatch is starting it again.",
  noWorkerData: "No data until a worker connects.",
  machineFailed: "Can't load this machine's data right now.",
  settingsNotLoaded: "Can't load this machine's settings right now.",
  watchOn: "Watch pull requests on ",
  save: "Save settings",
  saveOf: "Save settings of ",
  keptTaps: "Your taps without a loaded pull request",
  noPrs: "No open pull requests.",
  brakeOff: "Brake: off, reviews can start.",
  brakeHolding: "Brake holding: ",
  until: " until ",
  login: "Claude login: ",
  expiresSoon: "The Claude login expires soon: ",
  noPoll: "No poll yet.",
  lastPoll: "Last poll: ",
  noError: "No errors.",
  lastError: "Last error: ",
  skipped: "Skipped: ",
  trusted: "trusted",
  untrusted: "not trusted",
  noRound: "Not reviewed yet",
  round: "Round ",
  clean: "clean",
  notClean: "not clean",
  onlyNits: "only nits",
  oneNit: "1 nit goes to the backlog when it merges",
  manyNits: " nits go to the backlog when it merges",
  oneNitAlone: "1 nit goes to the backlog when it merges on its own",
  manyNitsAlone: " nits go to the backlog when it merges on its own",
  current: "current",
  outdated: "outdated",
  tests: "tests ",
  testsUnknown: "tests not run",
  mergeable: "mergeable",
  notMergeable: "not mergeable",
  mergeableUnknown: "mergeable unknown",
  lastRun: "Last run ",
  running: "Running since ",
  consent: "Consent",
  merge: "Merge",
  mergeRelease: "Merge release",
  cancel: "Cancel",
  reviewAgain: "Review again",
  reviewNow: "Review now",
  reviewFailed: "Review failed.",
  retries: " PRWatch tries once more on its own.",
  waitsForTap: " PRWatch waits for your tap.",
  reason: "Reason: ",
  confirmConsent: "Tap again to consent to ",
  confirmMerge: "Tap again to merge ",
  confirmMergeRelease: "Tap again to merge release ",
  by: "by ",
  saved: "Saved.",
  noChanges: "Nothing changed.",
  defaultMode: "Default mode",
  effectiveMode: "Reviews run in mode ",
  rootError: " root: ",
  rootPoll: " last poll: ",
  noRootPoll: "none yet",
  job: "job ",
  release: "release",
  needsRework: "needs rework",
  reviewsReused: "reviews reused",
  fullReview: "full review",
  copy: "Copy",
  copied: "Copied",
  copyFailed: "Copy failed",
};

// The values in the list of changes above Save.
const ChangeTexts = {
  on: "on",
  off: "off",
  everyProject: "every project",
  notSet: "not set",
};

// The Updates block's fixed texts.
const UpdateTexts = {
  installed: "Installed: PRWatch ",
  installedDev: "Installed: a development build of PRWatch (not a release).",
  installedUnknown: "Installed: unknown version.",
  loadFailed: "Can't load the update settings. Try again later.",
  settingsUnreadable: "Can't read the update setting.",
  autoUpdateFailed: "Can't change the update setting. Try again.",
  channelFailed: "Can't change the update channel. Try again.",
  intervalFailed: "Can't change the update interval. Try again.",
  lastChecked: "Last checked ",
  notChecked: "Not checked yet",
  lastCheckFailed: "Can't load when the updater last checked.",
  nextCheck: "Next check due about ",
  nextCheckUnknown: "Next check due at the updater's next wake-up.",
  wakeNote: " The updater wakes every 15 minutes, so a check can come up to 15 minutes later.",
  resultMissing: "Last update: none yet.",
  resultRefused: "Can't read the last update result.",
  resultFolderNotPrivate: "Can't read the last update result: the data folder must be private (mode 0700). Run: chmod 700 ",
  resultFolderNotPrivateUnknown: "Can't read the last update result: the data folder must be private (mode 0700). Run chmod 700 on PRWatch's data folder.",
  resultLoadFailed: "Can't load the last update result.",
  updated: "Last update: installed ",
  updatedFrom: " (was ",
  updatedEnd: ")",
  failed: "Last update: ",
  failedTo: " failed",
  on: " on ",
};

// The fixed text of each update_failed reason; any other code shows UpdateFailedFallback.
const UpdateFailedReasons = {
  check: ": the download did not pass its checks.",
  no_answer: ": the new version did not answer, so the old one was put back.",
  swap: ": the new version could not be put in place.",
  bootstrap_failed: ": the new version could not be started.",
  rollback_failed: ": putting the old version back failed. Check PRWatch on the Mac.",
};
const UpdateFailedFallback = ".";

// The update interval choices in minutes, in the order the select shows them.
const UpdateIntervals = [30, 60, 120, 360, 720];

// A version as the updater writes it, and a UTC time as RoomKit and PRWatch send it (whole seconds).
const UpdateVersion = /^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$/;
const UpdateTime = /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$/;

// A Cancel, a settings change or a tap signed for a worker that then went away: PRWatch drops it and never sends it
// later. Only a waiting tap is kept (docs/waiting-taps.md).
const WorkerNotRunning = "Not sent: the review worker isn't running. Try again in a moment.";

// The same for a worker on another machine: PRWatch starts none, and it may run and only be cut off.
const WorkerAway = "Not sent: the review worker isn't connected.";

// True once the page server has said that its worker is on another machine.
let remoteWorker = false;

function refusalText(text) {
  return remoteWorker && text === WorkerNotRunning ? WorkerAway : text;
}

// A tap or settings change that named no paired machine; the list of machines is loaded again.
const WorkerRequired = "Nothing was sent: several machines are paired, and this page didn't say which one it meant. The list of machines is loaded again.";
const UnknownWorker = "Nothing was sent: this machine isn't paired any more. The list of machines is loaded again.";

// The commands of docs/face-id-devices.md that the user runs on the worker's machine.
const AddressCommand = "scripts/launch-agent.sh devices address <address>";
const ConfirmCommand = "scripts/launch-agent.sh devices confirm";
const RemoveCommand = "scripts/launch-agent.sh devices remove <name>";

// The texts of a tap that ended before it was sent.
const TapTexts = {
  openAddress: "Nothing was sent. To confirm taps with Face ID, open this page at ",
  noPasskeys: "Nothing was sent: this browser can't use passkeys. Open the page in Safari to confirm with Face ID or Touch ID.",
  notConfirmed: "Nothing was sent: the tap wasn't confirmed with Face ID or Touch ID. Tap again.",
  failed: "Nothing was sent: this device couldn't confirm the tap with Face ID or Touch ID. Tap again.",
  noAnswer: "Nothing was sent: the review worker didn't answer. Tap again.",
  away: "Nothing was sent: the review worker isn't connected, and a Cancel tap doesn't wait for it. Tap again when it is back.",
};

// The same for a settings change.
const SettingsTapTexts = {
  openAddress: "Nothing was saved. To confirm changes with Face ID, open this page at ",
  noPasskeys: "Nothing was saved: this browser can't use passkeys. Open the page in Safari to confirm with Face ID or Touch ID.",
  notConfirmed: "Nothing was saved: the change wasn't confirmed with Face ID or Touch ID. Try again.",
  failed: "Nothing was saved: this device couldn't confirm the change with Face ID or Touch ID. Try again.",
  noAnswer: "Nothing was saved: the review worker didn't answer. Try again.",
  away: "Nothing was saved: the review worker isn't connected, and changes don't wait for it. Try again when it is back.",
};

// The fixed texts of the request routes' error codes (POST /api/prs/challenge, review, merge, cancel).
const RequestErrors = {
  invalid_request: "PRWatch could not take this request. Check the factory roots in the settings.",
  root_not_ready: "PRWatch does not start reviews of this root yet. Nothing was sent.",
  unknown_pr: "This pull request is no longer open. The list has been reloaded.",
  stale_request: "The pull request got a new push. Check the new head, then tap again.",
  base_refused: "PRWatch does not review pull requests into this branch. Nothing was sent.",
  write_failed: "PRWatch could not save the request. Try again.",
  devices_unreadable: "Not sent: the worker's machine can't read its list of devices (devices.json), so it can't check Face ID. Correct or delete that file there, then register your devices again in Settings, under \"Face ID\".",
  no_address: "Not sent: the worker's machine doesn't know this page's address, so it can't check Face ID. Run `" + AddressCommand + "` in PRWatch's repo folder on that machine, then tap again.",
  face_id_no_device: "Not sent: no device is registered for this page's address. Open Settings, tap Register under \"Face ID\", then run `" + ConfirmCommand + "` in PRWatch's repo folder on the worker's machine.",
  machine_id_unusable: "Not sent: the file machine-id in PRWatch's data folder on the worker's machine can't be used. Correct or delete it there, then tap again.",
  face_id_required: "Not sent: taps on this machine need Face ID or Touch ID. Tap again.",
  face_id_expired: "Not sent: this confirmation was too old or used already. Tap again.",
  face_id_refused: "Not sent: the worker's machine didn't accept this confirmation. Tap again. If that doesn't help and Settings still lists this device under \"Face ID\", run `" + RemoveCommand + "` in PRWatch's repo folder on the worker's machine, then register it again.",
  key_not_private: "Not sent: the Game Factory's signing key or its folder has the wrong owner or permissions. Make both your own, with mode 600 for the key file and 700 for its folder. Then tap again.",
  key_invalid: "Not sent: the Game Factory's signing key couldn't be read or isn't valid. Tap again. If that doesn't help, remove the key file (if it or its folder is a link, remove that link), run `python3 factory/tools/job.py pr key` in the Game Factory, then tap again.",
  not_on_windows: "Reviews and actions don't work on Windows yet.",
  worker_not_running: WorkerNotRunning,
  worker_required: WorkerRequired,
  unknown_worker: UnknownWorker,
  worker_no_answer: "The review worker didn't answer. Check the pull request before you tap again.",
  tap_used: "This tap reached the review worker before, and a tap never counts twice. It may have started: check the pull request before you tap again.",
  tap_expired: "Not sent: this tap was more than 24 hours old. Tap again if you still want it.",
  tap_clock: "Not kept: the clocks of this device and of PRWatch's machine differ by more than 5 minutes. Correct them, then tap again.",
  not_yet: "Not sent: the review worker hasn't checked GitHub since this tap. Tap again.",
  tap_replaced: "Not sent: you tapped this pull request again after this tap.",
  used_taps_unusable: "Not sent: the worker's machine can't use its list of used taps (used-taps.json in PRWatch's data folder). Correct or delete that file there, then tap again.",
  tap_waiting: "Not kept: a tap for this pull request is waiting already.",
  too_many_waiting: "Not kept: too many taps are kept already. Try again when the review worker is back.",
  not_saved: "Not kept: PRWatch couldn't save this tap in waiting-taps.json, in its data folder on the page server. Check that file, then tap again.",
};

// The names of the taps that can wait, by action.
const WaitingNames = {
  review: "Review",
  consent: "Consent",
  merge: "Merge",
};

// Why a waiting tap ended without starting anything, by the worker's code (GET /api/waiting-taps error). tap_used isn't
// here: that tap may have started, and only its answer was lost (UsedTap).
const EndedTaps = {
  invalid_request: "the worker's machine couldn't take it. Check the factory roots in the settings.",
  root_not_ready: "PRWatch does not start reviews of this root yet.",
  unknown_pr: "the pull request is no longer open.",
  stale_request: "the pull request got a new push. Check the new head, then tap again.",
  base_refused: "PRWatch does not review pull requests into this branch.",
  write_failed: "the worker's machine couldn't save the request. Tap again.",
  devices_unreadable: "the worker's machine can't read its list of devices (devices.json), so it couldn't check Face ID. Correct or delete that file there, then register your devices again.",
  no_address: "the worker's machine doesn't know this page's address, so it couldn't check Face ID. Run `" + AddressCommand + "` in PRWatch's repo folder on that machine, then tap again.",
  face_id_no_device: "no device is registered for this page's address any more. Register one in Settings, under \"Face ID\", then tap again.",
  machine_id_unusable: "the file machine-id in PRWatch's data folder on the worker's machine can't be used. Correct or delete it there, then tap again.",
  face_id_required: "taps on this machine need Face ID or Touch ID. Tap again.",
  face_id_expired: "the confirmation with Face ID was too old or used already. Tap again.",
  face_id_refused: "the worker's machine didn't accept the confirmation with Face ID. Tap again.",
  key_not_private: "the Game Factory's signing key or its folder has the wrong owner or permissions. Make both your own, with mode 600 for the key file and 700 for its folder. Then tap again.",
  key_invalid: "the Game Factory's signing key couldn't be read or isn't valid. Tap again. If that doesn't help, create the key again.",
  not_on_windows: "reviews and actions don't work on Windows yet.",
  tap_clock: "its time was more than 5 minutes ahead of the clock of the worker's machine. Correct the clocks, then tap again.",
  tap_replaced: "you tapped this pull request again after it.",
  used_taps_unusable: "the worker's machine can't use its list of used taps (used-taps.json in PRWatch's data folder). Correct or delete that file there, then tap again.",
};
const UsedTap = "reached the review worker before, and a tap never counts twice. It may have started: check the pull request before you tap again.";
const EndedFallback = "the worker's machine refused it. Tap again if you still want it.";

// Shown instead of the waiting taps when the page server can't use their file.
const WaitingUnreadable = "PRWatch can't use its list of waiting taps (waiting-taps.json in its data folder on the page server), so it shows and sends none. Correct or delete that file there.";

// The fixed texts of the settings route's error codes.
const SettingsErrors = {
  invalid_settings: "Some settings are not valid. See the marked fields.",
  save_failed: "PRWatch could not save the settings. Try again.",
  paths_only_on_machine: "Not saved: folders and the Claude program can't be changed on this page. Run `scripts/launch-agent.sh paths` on the worker's machine. If you didn't try that, reload the page.",
  remote_settings: "Not saved: the review worker runs on another machine, so without Face ID this page can only switch watching off. For everything else, switching it on again included, register a device in Settings, under \"Face ID\", then try again.",
  devices_unreadable: "Not saved: the worker's machine can't read its list of devices (devices.json), so it can't check Face ID. Correct or delete that file there, then register your devices again in Settings, under \"Face ID\".",
  no_address: "Not saved: the worker's machine doesn't know this page's address, so it can't check Face ID. Run `" + AddressCommand + "` in PRWatch's repo folder on that machine, then try again.",
  face_id_no_device: "Not saved: no device is registered for this page's address. Tap Register in Settings, under \"Face ID\", then run `" + ConfirmCommand + "` in PRWatch's repo folder on the worker's machine.",
  machine_id_unusable: "Not saved: the file machine-id in PRWatch's data folder on the worker's machine can't be used. Correct or delete it there, then try again.",
  face_id_required: "Not saved: settings on this machine need Face ID or Touch ID. Try again.",
  face_id_expired: "Not saved: this confirmation was too old or used already. Try again.",
  face_id_refused: "Not saved: the worker's machine didn't accept this confirmation. Try again. If that doesn't help and Settings still lists this device under \"Face ID\", run `" + RemoveCommand + "` in PRWatch's repo folder on the worker's machine, then register it again.",
  worker_not_running: WorkerNotRunning,
  worker_required: WorkerRequired,
  unknown_worker: UnknownWorker,
  worker_no_answer: "The review worker didn't answer. Check the settings before you save again.",
};

// For settings refused as not valid once the form shows another machine: no field is marked then.
const InvalidElsewhere = "The settings weren't saved: some of them are not valid.";

// The fixed text for each shared field invalid_settings can name; "roots" is a root section of the wrong shape.
const SettingsFieldErrors = {
  enabled: "Watching needs at least one factory root and the Claude program. Set them with the commands in Settings, on the worker's machine.",
  roots: "PRWatch does not know one of the root settings. Reload the page.",
  pollMinutes: "Enter whole minutes from 1 to 60.",
  quietMinutes: "Enter whole minutes from 0 to 120.",
  maxBudgetUsd: "Enter an amount from 0.1 to 20.",
  brakeFiveHourPercent: "Enter a percentage from 1 to 100.",
  brakeSevenDayPercent: "Enter a percentage from 1 to 100.",
  brakeFiveHourUsd: "Enter an amount from 0.5 to 500.",
  brakeSevenDayUsd: "Enter an amount from 0.5 to 500.",
  brakeRunsPerHour: "Enter a whole number from 1 to 60.",
  claudePath: "The stored program isn't valid, so no setting but switching off can be saved. Reconnect it, or change it with the command above, then try again.",
  _unknown: "PRWatch does not know one of the settings. Reload the page.",
};

// The fixed text for each field of a root that invalid_settings can name as roots.<kind>.<field>.
const RootFieldErrors = {
  path: "The stored folder isn't valid, so no setting but switching off can be saved. Reconnect it, or change it with the command above, then try again.",
  projects: "Choose projects this root knows, or none for every project.",
  reviewerMode: "Choose a mode from this root's factory/modes.json.",
  autoReviewTrusted: "Turn this on or off.",
  autoMergeTrusted: "Turn this on or off.",
};

const NetworkError = "Can't reach PRWatch. Check the connection and try again.";
const ErrorFallback = "Something went wrong. Try again.";

// The fixed texts of the status file's lastError codes.
const StatusErrors = {
  settings_unreadable: "The settings file can't be used, so the defaults are in use and watching is off. If a folder or the Claude program moved or isn't connected, reconnect it, or run `scripts/launch-agent.sh paths` on the worker's machine. For any other fault, correct the file, or save the settings below to replace it and then set the paths with that command.",
  status_write_failed: "PRWatch could not save its status file.",
  python_missing: "python3 was not found, so PRWatch can't poll.",
  git_missing: "git was not found, so PRWatch can't poll. Install it, or set it with `.\\src\\PRWatch\\bin\\Debug\\net10.0\\PRWatch.Worker.exe paths --git-program <file>` in PRWatch's repo folder. A program behind a link or inside a factory root is not used.",
  gh_missing: "gh was not found, so PRWatch can't poll. Install it, or set it with `.\\src\\PRWatch\\bin\\Debug\\net10.0\\PRWatch.Worker.exe paths --gh-program <file>` in PRWatch's repo folder. A program behind a link or inside a factory root is not used.",
  poll_timeout: "The last poll took too long and was stopped.",
  poll_failed: "The last poll failed.",
  poll_output_invalid: "The last poll printed something PRWatch can't read.",
  claude_not_found: "claude not found. Change its path with the command in Settings, on the worker's machine.",
  model_unknown: "The reviewer mode has no model. Check the reviewer mode in the settings.",
  run_failed: "The last review run could not start.",
  ledger_write_failed: "PRWatch could not save its usage ledger.",
};

// --- Windows ---

// The command that changes the paths on Windows, in PRWatch's repo folder (docs/windows.md).
const WindowsPaths = ".\\src\\PRWatch\\bin\\Debug\\net10.0\\PRWatch.Worker.exe paths";

// The page's lines while reviews and the Game Factory don't work on Windows.
const NoReviews = RequestErrors.not_on_windows;
const NoFaceId = "Face ID doesn't work on Windows yet.";
const NoGame = "The Game Factory doesn't work on Windows yet.";

// The fixed texts that differ on Windows, per list of texts.
const WindowsTexts = [
  [RequestErrors, {
    no_address: RequestErrors.not_on_windows,
    face_id_no_device: RequestErrors.not_on_windows,
    face_id_refused: RequestErrors.not_on_windows,
  }],
  [SettingsErrors, {
    remote_settings: "Not saved: the review worker runs on another machine, so this page can only switch watching off. For everything else, switching it on again included, run `./PRWatch.Worker disconnect` in PRWatch's app folder on the worker's machine and use its own page.",
    no_address: NoFaceId,
    face_id_no_device: NoFaceId,
    face_id_refused: NoFaceId,
    paths_only_on_machine: "Not saved: folders and programs can't be changed on this page. Run `" + WindowsPaths + "` in PRWatch's repo folder. If you didn't try that, reload the page.",
  }],
  [SettingsFieldErrors, {
    enabled: "Watching needs the Claude factory root. Set it with the command in Settings.",
  }],
  [StatusErrors, {
    settings_unreadable: "The settings file can't be used, so the defaults are in use and watching is off. If a folder or a program moved, run `" + WindowsPaths + "` in PRWatch's repo folder. If another user owns the file or may open it, or it has another fault, correct or remove it, then set the paths with that command.",
    python_missing: "python was not found, so PRWatch can't poll. Install it, or set it with `" + WindowsPaths + " --python-program <file>` in PRWatch's repo folder. A program behind a link or inside a factory root is not used.",
  }],
];

// True once the page server has said that it runs on Windows.
let onWindows = false;

// Changes the page for Windows, once: the texts, the commands in Settings, and no updates, limits of reviews or Game
// Factory settings, which don't exist there yet.
function showWindows() {
  if (onWindows) {
    return;
  }
  onWindows = true;
  for (const [texts, changed] of WindowsTexts) {
    Object.assign(texts, changed);
  }
  for (const line of document.querySelectorAll(".path-command")) {
    const code = line.querySelector("code");
    code.textContent = code.textContent.replace("scripts/launch-agent.sh paths", WindowsPaths);
  }
  for (const id of ["updates", "limits", "root-game"]) {
    document.getElementById(id).hidden = true;
  }
  // Changes aren't listed there.
  renderChanges();
  // The long command paths stay inside the status card.
  document.getElementById("status-bar").classList.add("windows");
}

// Why the token brake holds.
const BrakeReasons = {
  rate_limited: "Claude's rate limit was reached",
  five_hour_usage: "the 5-hour plan usage passed its setting",
  seven_day_usage: "the weekly plan usage passed its setting",
  five_hour_cost: "the 5-hour cost passed its setting",
  seven_day_cost: "the 7-day cost passed its setting",
  runs_per_hour: "the runs per hour reached their setting",
};

const LoginStates = {
  unknown: "not checked yet",
  ok: "signed in",
  needs_login: "needs login. Run claude on the Mac and sign in, then save the settings.",
};

const SkipReasons = {
  gh_missing: "gh is missing",
  no_remote: "no GitHub remote",
  gh_failed: "gh failed",
  unknown: "not a known project",
  job_active: "a factory job is running",
};

const RunResults = {
  ok: "finished",
  error: "ended with an error",
  budget: "stopped at its budget",
  timeout: "took too long and was stopped",
  output_too_large: "printed too much and was stopped",
  auth: "needs a Claude login",
  stopped: "was stopped before it finished",
  no_round: "ended without a finished review",
};

const Stages = {
  review: "in review",
  merged: "merged",
  closed: "closed",
};

const TestResults = {
  pass: "pass",
  fail: "fail",
  none: "none",
};

const Requests = {
  review: "Review requested, waiting for the next poll.",
  merge: "Merge requested, waiting for the next poll.",
  cancel: "Cancel requested, waiting for the next poll.",
};

// Shown instead of Requests while the token brake holds a request that has not run yet (brakeWait): the tap's
// name, then the brake's end as local HH:MM, or the no-time text when brake.until is unset.
const BrakeWaits = {
  review: "Review",
  merge: "Merge",
  cancel: "Cancel",
};
const BrakeWaitsUntil = " waits for the brake until ";
const BrakeWaitsNoTime = " waits for the brake.";

// Shown for a request the last run already used (requestUnused): only a new tap sends it again.
const RequestUnused = "The last run did not use this request. Tap again to send it once more.";

// Shown for a signed tap that expired before a run used it (requestExpired), by the tap's name.
const ExpiredTaps = {
  merge: "Your Merge tap expired after 24 hours. Tap again if you still want it.",
  consent: "Your Consent tap expired after 24 hours. Tap again if you still want it.",
};

// Why a PR waits for its review (waiting): the check before the run failed, it could not be tagged on GitHub, or its root
// starts no runs yet.
const Waitings = {
  unreachable: "Waiting: the repository can't be reached. PRWatch tries again at a later poll.",
  timeout: "Waiting: GitHub didn't answer in time. PRWatch tries again at a later poll.",
  login_check_failed: "Waiting: the GitHub login check failed. Check `gh auth status`. PRWatch tries again at a later poll.",
  tag_failed: "Waiting: the tag on GitHub couldn't be read or set. PRWatch tries again at a later poll.",
  root_not_ready: "Reviews of this root start once its permission lists are pinned",
};

// Shown instead of a machine name that PRWatch does not pass on.
const OtherMachine = "another machine";

// Shown for a PR whose base PRWatch does not review (baseRefused); never the base's own name.
const BaseRefusedProject = "PRWatch reviews only pull requests into develop here. Change the base branch on GitHub.";
const BaseRefusedGame = "PRWatch reviews only pull requests into develop or main here. Change the base branch on GitHub.";

const Fallback = "unknown";

// The Limits panel's headline per state (GET /api/limits headline.state); a brake adds its reason, value and time.
const LimitStates = {
  off: "Off: watching is turned off.",
  needs_login: "Held: Claude needs a login.",
  claude_not_found: "Held: claude not found.",
  model_unknown: "Held: the reviewer mode has no model.",
  brake: "Held: ",
  update_lock: "Held: an update is running.",
  running: "A review is running.",
  ready: "Ready",
};

// The name of each brake reason in the Limits panel.
const LimitBrakes = {
  rate_limited: "Rate limit",
  five_hour_usage: "5-hour plan usage",
  seven_day_usage: "Weekly plan usage",
  five_hour_cost: "5-hour cost",
  seven_day_cost: "7-day cost",
  runs_per_hour: "Runs in the last hour",
};

// How each brake reason's value and threshold are shown.
const LimitUnits = {
  rate_limited: "none",
  five_hour_usage: "percent",
  seven_day_usage: "percent",
  five_hour_cost: "money",
  seven_day_cost: "money",
  runs_per_hour: "count",
};

const LimitTexts = {
  of: " of ",
  until: " until ",
  holds: " · holds",
  reached: "reached",
  notReached: "not reached",
  noData: "no data yet",
  unknown: "unknown",
  stale: "Can't load the limits right now.",
};

// What else stops a review (blockers[].code); update_lock, root_error and skipped add their details.
const LimitBlockers = {
  off: "Watching is off.",
  needs_login: "Claude needs a login.",
  claude_not_found: "claude not found. Change its path with the command in Settings, on the worker's machine.",
  model_unknown: "The reviewer mode has no model. Check the reviewer mode in the settings.",
  update_lock: "Update lock: ",
  root_error: " root: ",
  skipped: "Skipped: ",
};

// Who holds the update lock (blockers[].reason of update_lock).
const LockHolders = {
  updater: "the updater is installing a new version.",
  run: "a review run is going on.",
};

const NumberFields = [
  "pollMinutes", "quietMinutes", "maxBudgetUsd", "brakeFiveHourPercent", "brakeSevenDayPercent",
  "brakeFiveHourUsd", "brakeSevenDayUsd", "brakeRunsPerHour",
];
// The fields of each root section, by kind of input.
const RootCheckFields = ["autoReviewTrusted", "autoMergeTrusted"];

let refreshTimer = null;
// The one armed Consent or Merge button: { machine, root, project, number, action, headSha, until }, its button as last
// drawn, and the timer that disarms it.
let armed = null;
let armedButton = null;
let armTimer = null;
// The armed Remove or "Turn all off" button: { button, label, note, until, timer }.
let armedControl = null;
// True from a tap or settings change that needs Face ID until its answer: no other one starts meanwhile, and the
// settings form can't be edited.
let confirming = false;
// The line "All machines are off." as last written, or null when "Turn all off" was answered otherwise.
let allOffLine = null;
// The machines on the page: one without an id while this page server has a worker of its own or none is paired.
let machines = [newMachine(null)];
// The machine whose settings the form shows, and those settings as loaded.
let chosen = machines[0];
let loadedSettings = null;
// How often the connection was asked for: an answer that a newer question overtook is dropped.
let connectionAsks = 0;
// The ids of the machines in the list with Remove, as last drawn.
let pairedIds = [];
// How many blocks were made, for the ids that tie each switch to its label.
let blockCount = 0;
// The updater's last check (a UTC time string, or null) as last loaded, for the next-due line.
let updateLastCheck = null;
// True while the update settings failed to load: the last-check and next-due lines then stay empty.
let updateSettingsFailed = false;

// --- Machines ---

// One machine: its id and name, its last loaded settings (settingsFailure says why there are none), the PR the user just
// tapped (sent) and how its loads went. settingsFaceId says whether a settings change needs Face ID, and switching that
// one of its switch is on the way. prsBody is its last loaded PR list, and waitingTaps are the taps kept for it
// (waitingError says why they can't be told). nodes is null for the only machine, which uses the page's own elements.
function newMachine(id) {
  return { id: id, name: "", nodes: null, block: null, settings: null, settingsFailure: "", sent: null, noData: false,
    connected: false, missing: false, unlisted: false, relisted: false, loading: false, again: false,
    devices: null, devicesLoading: false, settingsFaceId: false, switching: false,
    prsBody: null, waitingTaps: [], waitingError: "" };
}

function several() {
  return machines.length > 1;
}

// The element that shows this part of machine; id is a fixed id of index.html.
function part(machine, id) {
  return machine.nodes === null ? document.getElementById(id) : machine.nodes.get(id);
}

function showPart(machine, id, text) {
  const node = part(machine, id);
  node.textContent = text;
  node.hidden = text === "";
}

// The query that names machine; without an id the server means its only one.
function workerQuery(machine) {
  return machine.id === null ? "" : "?worker=" + machine.id;
}

// The label of a known root kind, else null.
function rootLabel(kind) {
  return typeof kind === "string" && RootKinds.includes(kind) ? RootLabels[kind] : null;
}

// A fixed text from map for code, else fallback; never the code itself.
function textFor(map, code, fallback) {
  return typeof code === "string" && Object.prototype.hasOwnProperty.call(map, code) ? map[code] : fallback;
}

// True while pr's row shows why it waits: an expired tap has its own line, and "Tap Review" is no help once a tap is
// pending.
function showsWaiting(pr) {
  const pending = pr.request && pr.requestUnused !== true;
  return Boolean(pr.waiting) && !pr.requestExpired && !(pr.waiting === "reviewed_elsewhere" && pending);
}

// Why pr waits. Two of the codes name the other machine (waitingOn).
function waitingText(pr) {
  const machine = typeof pr.waitingOn === "string" && pr.waitingOn ? pr.waitingOn : OtherMachine;
  if (pr.waiting === "tagged") {
    return `Waiting: ${machine} is working on this pull request.`;
  }
  if (pr.waiting === "reviewed_elsewhere") {
    return `Reviewed by ${machine}. Tap Review to review it here too.`;
  }
  return textFor(Waitings, pr.waiting, Fallback);
}

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) {
    node.className = className;
  }
  if (text !== undefined) {
    node.textContent = text;
  }
  return node;
}

function formatTime(value) {
  if (typeof value !== "string") {
    return "";
  }
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return date.toLocaleString([], { dateStyle: "short", timeStyle: "short" });
}

// A time as 24-hour HH:MM, or "" for a non-string or an invalid date.
function formatClock(value) {
  if (typeof value !== "string") {
    return "";
  }
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return date.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
}

// Local HH:MM (both parts zero-padded) of an ISO time, or "" for a missing or invalid value.
function formatBrakeClock(value) {
  if (typeof value !== "string") {
    return "";
  }
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  return String(date.getHours()).padStart(2, "0") + ":" + String(date.getMinutes()).padStart(2, "0");
}

// The brake hint of a PR row (fixed texts and the formatted time only), or "" when it has none.
function brakeWaitText(brake) {
  const action = brake && typeof brake === "object" ? textFor(BrakeWaits, brake.action, "") : "";
  if (!action) {
    return "";
  }
  const clock = formatBrakeClock(brake.until);
  return clock ? action + BrakeWaitsUntil + clock : action + BrakeWaitsNoTime;
}

function capped(value, max) {
  return typeof value === "string" ? value.slice(0, max) : "";
}

function showMessage(id, text) {
  const node = document.getElementById(id);
  node.textContent = text;
  node.hidden = text === "";
}

function showHome() {
  document.getElementById("top").hidden = false;
  document.getElementById("home").hidden = false;
}

async function readJson(response) {
  try {
    return await response.json();
  } catch {
    return null;
  }
}

// --- Status bar ---

function renderStatus(machine, status) {
  const brake = status && status.brake;
  if (brake && brake.holding === true) {
    const until = formatTime(brake.until);
    showPart(machine, "status-brake",
      Texts.brakeHolding + textFor(BrakeReasons, brake.reason, Fallback) + (until ? Texts.until + until : ""));
  } else {
    showPart(machine, "status-brake", Texts.brakeOff);
  }

  const login = (status && status.login) || {};
  let loginText = Texts.login + textFor(LoginStates, login.state, Fallback);
  if (login.expiresSoon === true) {
    loginText += " " + Texts.expiresSoon + formatTime(login.credentialExpiresAt);
  }
  showPart(machine, "status-login", loginText);
  part(machine, "status-login").classList.toggle("warn",
    login.state === "needs_login" || login.expiresSoon === true);

  // One line per root kind with a good or failed poll, a fixed label and the time only through formatClock;
  // with neither, the global line.
  const rootPolls = part(machine, "status-root-polls");
  rootPolls.replaceChildren();
  const polledRoots = status && status.rootPolls && typeof status.rootPolls === "object" ? status.rootPolls : {};
  const erredRoots = status && status.rootErrors && typeof status.rootErrors === "object" ? status.rootErrors : {};
  for (const kind of RootKinds) {
    const polled = Object.prototype.hasOwnProperty.call(polledRoots, kind);
    if (polled || Object.prototype.hasOwnProperty.call(erredRoots, kind)) {
      const at = polled ? formatClock(polledRoots[kind]) : "";
      rootPolls.append(element("li", "", RootLabels[kind] + Texts.rootPoll + (at || Texts.noRootPoll)));
    }
  }
  if (!rootPolls.hasChildNodes()) {
    const poll = formatTime(status && status.lastPoll);
    rootPolls.append(element("li", "", poll ? Texts.lastPoll + poll : Texts.noPoll));
  }

  const error = status && status.lastError;
  const errorLine = part(machine, "status-error");
  if (error && typeof error.code === "string") {
    const at = formatTime(error.at);
    showPart(machine, "status-error",
      Texts.lastError + textFor(StatusErrors, error.code, ErrorFallback) + (at ? " (" + at + ")" : ""));
    errorLine.classList.add("warn");
  } else {
    showPart(machine, "status-error", Texts.noError);
    errorLine.classList.remove("warn");
  }

  // Each failed root's poll error, a fixed text per kind and code.
  const rootErrors = part(machine, "status-root-errors");
  rootErrors.replaceChildren();
  const failedRoots = status && status.rootErrors && typeof status.rootErrors === "object" ? status.rootErrors : {};
  for (const kind of RootKinds) {
    const failed = Object.prototype.hasOwnProperty.call(failedRoots, kind) ? failedRoots[kind] : null;
    if (failed && typeof failed.code === "string") {
      rootErrors.append(element("li", "", RootLabels[kind] + Texts.rootError
        + textFor(StatusErrors, failed.code, ErrorFallback)));
    }
  }

  const skipped = part(machine, "status-skipped");
  skipped.replaceChildren();
  for (const skip of Array.isArray(status && status.skipped) ? status.skipped : []) {
    const label = rootLabel(skip.root);
    skipped.append(element("li", "", Texts.skipped + (label ? label + " · " : "") + capped(skip.project, 64) + ": " +
      textFor(SkipReasons, skip.reason, Fallback)));
  }
}

// --- Connection to a worker on another machine ---

const ConnectionTexts = {
  region: "Review worker",
  connected: " is connected.",
  away: " isn't connected.",
  lastConnected: " Last connected ",
  lastState: " This is the last known state.",
  noState: " There is no data until it connects.",
  noWorker: "No data yet. The page fills in when a worker connects.",
  pairing: " wants to pair",
  code: "Code: ",
  compare: "Compare the name and the code with the terminal on that machine. Answer y there only if both are the same.",
  confirm: "Then run the command 'confirm' on a machine that is paired already.",
  notYours: "You didn't start this? Then do nothing. The code ends by itself within 10 minutes.",
  countOf: " of ",
  count: " machines are connected.",
  olderWorker: "A machine that tries to connect has a PRWatch that is too old for this page. Update PRWatch on that machine. Taps that already wait are kept for up to 24 hours.",
  olderPage: "This page's PRWatch is too old for a machine that tries to connect. Update PRWatch on the machine that serves this page. Taps that already wait are kept for up to 24 hours.",
  unreadableName: "Machine ",
};

// What the page says about one machine under a name that is safe to show.
function machineLine(name, data) {
  if (data.connected === true) {
    return name + ConnectionTexts.connected;
  }
  const last = formatTime(data.lastConnectedAt);
  return name + ConnectionTexts.away
    + (last === "" ? "" : ConnectionTexts.lastConnected + last + ".")
    + (data.hasState === true ? ConnectionTexts.lastState : ConnectionTexts.noState);
}

function connectionLine(data) {
  if (typeof data.name !== "string" || !WorkerName.test(data.name)) {
    return ConnectionTexts.noWorker;
  }
  return machineLine(data.name, data);
}

function renderPairing(pairing) {
  const block = document.getElementById("pairing");
  if (!pairing || typeof pairing.name !== "string" || !WorkerName.test(pairing.name)
      || typeof pairing.code !== "string" || !PairingCode.test(pairing.code)) {
    if (block.shown) {
      block.replaceChildren();
      block.shown = "";
    }
    return;
  }
  // Written only on a change: a screen reader reads this region again each time.
  const shown = [pairing.name, pairing.code, pairing.needsConfirm === true].join("\n");
  if (block.shown === shown) {
    return;
  }
  block.shown = shown;
  const lines = [
    element("h2", "pairing-title", pairing.name + ConnectionTexts.pairing),
    element("p", "pairing-code", ConnectionTexts.code + pairing.code),
    element("p", "pairing-help", ConnectionTexts.compare),
  ];
  if (pairing.needsConfirm === true) {
    lines.push(element("p", "pairing-help", ConnectionTexts.confirm));
  }
  lines.push(element("p", "pairing-help", ConnectionTexts.notYours));
  block.replaceChildren(...lines);
}

// Writes a text only when it differs, so that a screen reader doesn't read a region again.
function setLine(node, text) {
  if (node.textContent !== text) {
    node.textContent = text;
  }
}

// The names the page shows for workers, in their order: only a name that WorkerName accepts, and with the first digits
// of its id when another machine has the same one.
function shownNames(workers) {
  const names = workers.map(worker => typeof worker.name === "string" && WorkerName.test(worker.name)
    ? worker.name : "");
  return names.map((name, index) => {
    const short = workers[index].id.slice(0, ShortWorkerId);
    if (name === "") {
      return ConnectionTexts.unreadableName + short;
    }
    const same = names.filter(other => other.toLowerCase() === name.toLowerCase());
    return same.length > 1 ? name + " (" + short + ")" : name;
  });
}

// Asks for the paired machines and shows them. True when the server answered; false keeps the lines and the machines,
// but never a code; null when a newer question overtook this one.
async function loadConnection() {
  connectionAsks += 1;
  const ask = connectionAsks;
  let data = null;
  try {
    const response = await authFetch(ConnectionRoute, { cache: "no-store" });
    data = response.ok ? await readJson(response) : null;
  } catch {
    data = null;
  }
  if (ask !== connectionAsks) {
    return null;
  }
  if (!data) {
    renderPairing(null);
    return false;
  }
  if (data.windows === true) {
    showWindows();
  }
  const remote = data.remote === true;
  remoteWorker = remote;
  // A server from before several machines sends no list: one machine, and no id.
  const listed = remote && Array.isArray(data.workers);
  const workers = (listed ? data.workers : [])
    .filter(worker => worker && typeof worker.id === "string" && WorkerId.test(worker.id));
  showMachines(workers, shownNames(workers));
  renderPaired(listed);

  workers.forEach((worker, index) => { machines[index].connected = worker.connected === true; });
  const connected = workers.filter(worker => worker.connected === true).length;
  let text = "";
  if (several()) {
    text = String(connected) + ConnectionTexts.countOf + String(workers.length) + ConnectionTexts.count;
    machines.forEach((machine, index) => {
      const line = part(machine, "connection-line");
      setLine(line, machineLine(machine.name, workers[index]));
      line.classList.toggle("warn", workers[index].connected !== true);
      machine.noData = workers[index].connected !== true && workers[index].hasState !== true;
    });
  } else if (remote) {
    text = connectionLine(data);
    machines[0].noData = text === ConnectionTexts.noWorker || (data.connected !== true && data.hasState !== true);
  }
  // Two machines can be refused for the two reasons at once. A page with its own worker has these lines too.
  const refused = [
    typeof data.olderWorkerAt === "string" ? ConnectionTexts.olderWorker : "",
    typeof data.olderPageAt === "string" ? ConnectionTexts.olderPage : "",
  ].filter(reason => reason !== "").join(" ");
  const filled = remote || refused !== "";
  const region = document.getElementById("connection");
  region.classList.toggle("connection-filled", filled);
  // Named only while it can have a text, so that a screen reader finds no empty region on a page with its own worker.
  region.ariaLabel = filled ? ConnectionTexts.region : null;
  const line = document.getElementById("connection-line");
  setLine(line, text);
  line.classList.toggle("warn", remote && (several() ? connected < workers.length : data.connected !== true));
  setLine(document.getElementById("other-version"), refused);
  renderPairing(remote ? data.pairing : null);
  // The connection line says that there is no data: no other line says so too, or that it is loading.
  for (const machine of machines) {
    if (machine.noData) {
      showPart(machine, "home-status", "");
    }
  }
  return true;
}

// --- The machines' blocks ---

const MachineTexts = {
  confirmAllOff: "Tap again to turn all off",
  warnAllOff: "This turns every connected machine off; a review that runs finishes. To switch one on again on this page, it needs a device registered for Face ID.",
  turningOff: "Turning all machines off…",
  allOff: "All machines are off.",
  allOffFailed: "Can't tell whether the machines were turned off. Any of them may still start reviews. Try again.",
  stillStarts: " It may still start reviews.",
  remove: "Remove ",
  confirmRemove: "Tap again to remove ",
  warnRemove: " goes on reviewing until PRWatch restarts there, so turn it off first.",
  warnRemoveLast: " It is the last paired machine: the next one to pair needs no confirmation.",
  removed: " was removed.",
};

// What became of a machine that isn't off after "Turn all off".
const OffResults = {
  not_connected: " isn't connected, so nothing was sent to it.",
  no_answer: " didn't answer.",
  failed: " could not be turned off.",
};
const OffFallback = " could not be turned off.";

// The fixed texts of the remove route's error codes.
const RemoveErrors = {
  unknown_worker: "This machine isn't paired any more.",
  not_saved: "PRWatch could not save the list of machines, so the machine wasn't removed. Try again.",
  workers_unknown: "PRWatch can't read its list of machines (workers.json), so the machine wasn't removed.",
};

// The page's own elements that each of several machines gets a copy of, in this order.
const BlockParts = ["limits", "status-bar", "switch-row", "switch-error", "request-error", "prs"];

// The level of the headings inside a block: one below the machine's name.
const InnerLevel = "3";

// Gives machine a block of its own, not yet on the page: a copy of the page's elements without their ids.
function makeBlock(machine) {
  const nodes = new Map();
  const block = element("section", "machine");
  nodes.set("machine-name", element("h2", "machine-name"));
  nodes.set("connection-line", element("p", "connection-line"));
  nodes.set("home-status", element("p", "status", Texts.loading));
  block.append(...nodes.values());
  for (const id of BlockParts) {
    const copy = document.getElementById(id).cloneNode(true);
    for (const node of [copy, ...copy.querySelectorAll("[id]")]) {
      nodes.set(node.id, node);
      node.removeAttribute("id");
    }
    copy.hidden = false;
    block.append(copy);
  }
  // Only the page's own lines are live regions: several headlines would be read one after the other.
  nodes.get("limits-headline").removeAttribute("role");
  blockCount += 1;
  block.ariaLabelledByElements = [nodes.get("machine-name")];
  for (const heading of block.querySelectorAll("h2")) {
    if (heading !== nodes.get("machine-name")) {
      heading.ariaLevel = InnerLevel;
    }
  }
  nodes.get("enabled").id = "enabled-" + String(blockCount);
  nodes.get("enabled-label").htmlFor = nodes.get("enabled").id;
  nodes.get("enabled").addEventListener("change", () => toggleEnabled(machine));
  machine.nodes = nodes;
  machine.block = block;
}

// Empties machine's elements, so that nothing of another machine or of an older layout stays; its switch and its error
// lines are its own.
function clearParts(machine, switchError, requestError) {
  const headline = part(machine, "limits-headline");
  headline.textContent = Texts.loading;
  headline.classList.remove("limits-ready", "warn");
  renderLimitsBrakes(machine, []);
  renderLimitsBlockers(machine, []);
  for (const id of ["status-brake", "status-login", "status-error"]) {
    showPart(machine, id, "");
    part(machine, id).classList.remove("warn");
  }
  for (const id of ["status-root-polls", "status-root-errors", "status-skipped", "prs"]) {
    part(machine, id).replaceChildren();
  }
  part(machine, "enabled").checked = machine.settings !== null && machine.settings.enabled === true;
  updateSwitch(machine);
  showPart(machine, "switch-error", switchError);
  showPart(machine, "request-error", requestError);
}

// Moves machine to a block of its own, or to the page's elements. One that was on the page before (known) keeps its
// error lines.
function placeMachine(machine, ownBlock, known) {
  const errors = ["switch-error", "request-error"].map(id => known ? part(machine, id).textContent : "");
  if (ownBlock) {
    makeBlock(machine);
  } else {
    machine.nodes = null;
    machine.block = null;
  }
  clearParts(machine, ...errors);
}

// Takes a machine that isn't paired any more off the page. Its error stays readable, and an answer that still comes
// writes into elements that nobody sees.
function dropMachine(machine) {
  const ids = ["request-error", "switch-error"].map(id => part(machine, id).textContent);
  if (machine === chosen) {
    ids.push(document.getElementById("settings-error").textContent);
  }
  const error = ids.find(text => text !== "");
  if (error) {
    showMessage("machines-error", (machine.name === "" ? "" : machine.name + ": ") + error);
  }
  if (armed !== null && armed.machine === machine) {
    disarm();
  }
  if (machine.nodes === null) {
    makeBlock(machine);
    clearParts(machine, "", "");
  } else {
    machine.block.remove();
  }
}

// Puts the paired machines on the page. One uses the page's own elements, several get a block each; a machine that stays
// keeps its block, its armed button and what was typed.
function showMachines(workers, names) {
  const before = machines;
  const ids = workers.length === 0 ? [null] : workers.map(worker => worker.id);
  const next = ids.map(id => before.find(machine => machine.id === id) || newMachine(id));
  for (const machine of before.filter(one => !next.includes(one))) {
    dropMachine(machine);
  }
  machines = next;
  const list = document.getElementById("machines");
  for (const [index, machine] of next.entries()) {
    machine.name = names[index] || "";
    const known = before.includes(machine);
    if (!known || (machine.nodes !== null) !== several()) {
      placeMachine(machine, several(), known);
    }
    if (several()) {
      setLine(part(machine, "machine-name"), machine.name);
      setLine(part(machine, "enabled-label"), Texts.watchOn + machine.name);
    }
  }
  for (const id of BlockParts) {
    const own = document.getElementById(id);
    own.hidden = several() || (own.classList.contains("error") && own.textContent === "")
      || (onWindows && id === "limits");
  }
  list.hidden = !several();
  const blocks = several() ? next.map(machine => machine.block) : [];
  if (blocks.length !== list.children.length || blocks.some((block, index) => list.children[index] !== block)) {
    list.replaceChildren(...blocks);
  }
  document.getElementById("all-off").hidden = !several();
  document.getElementById("updates-scope").hidden = !several();
  if (!machines.includes(chosen)) {
    choose(machines[0]);
  }
  fillMachineChoice();
}

// The choice of machine above the settings form; its options change only with the machines.
function fillMachineChoice() {
  document.getElementById("settings-choice").hidden = !several();
  const select = document.getElementById("settings-machine");
  const shown = JSON.stringify(several() ? machines.map(machine => [machine.id, machine.name]) : []);
  if (select.dataset.shown !== shown) {
    select.dataset.shown = shown;
    select.replaceChildren(...(several() ? machines : []).map(machine => {
      const option = element("option", "", machine.name);
      option.value = machine.id;
      return option;
    }));
  }
  if (several()) {
    select.value = chosen.id;
  }
  showSaveLabel();
}

// The paired machines in Settings, each with its Remove; written only on a change, so an armed button stays. The answer
// to a Remove stays readable without a machine, until the list gains one.
function renderPaired(listed) {
  const paired = listed ? machines.filter(machine => machine.id !== null) : [];
  const list = document.getElementById("paired-list");
  const shown = JSON.stringify(paired.map(machine => [machine.id, machine.name]));
  const changed = list.dataset.shown !== shown;
  if (changed) {
    if (armedControl !== null && armedControl.note.id === "paired-note") {
      disarm();
    }
    clearWarning(document.getElementById("paired-note"));
  }
  document.getElementById("paired").hidden = paired.length === 0
    && document.getElementById("paired-note").textContent === ""
    && document.getElementById("paired-error").textContent === "";
  if (!changed) {
    return;
  }
  list.dataset.shown = shown;
  if (paired.some(machine => !pairedIds.includes(machine.id))) {
    document.getElementById("paired-note").replaceChildren();
    showMessage("paired-error", "");
  }
  pairedIds = paired.map(machine => machine.id);
  list.replaceChildren(...paired.map(machine => {
    const item = element("li", "paired-machine");
    item.append(element("span", "paired-name", machine.name));
    const button = element("button", "action action-cancel", MachineTexts.remove + machine.name);
    button.type = "button";
    askFirst(button, document.getElementById("paired-note"), MachineTexts.confirmRemove + machine.name,
      () => machine.name + MachineTexts.warnRemove + (several() ? "" : MachineTexts.warnRemoveLast),
      () => removeMachine(machine, button));
    item.append(button);
    return item;
  }));
}

function postOptions(body) {
  return {
    method: "POST",
    cache: "no-store",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  };
}

async function removeMachine(machine, button) {
  const note = document.getElementById("paired-note");
  showMessage("paired-error", "");
  showMessage("machines-error", "");
  const focused = document.activeElement === button;
  button.disabled = true;
  let response;
  try {
    response = await authFetch(RemoveWorkerRoute, postOptions({ worker: machine.id }));
  } catch {
    button.disabled = false;
    if (!tokenViewShown()) {
      showMessage("paired-error", NetworkError);
    }
    return;
  }
  button.disabled = false;
  if (response.ok) {
    note.replaceChildren(element("p", "", machine.name + MachineTexts.removed));
    // The button goes with its machine: the focus stays in this list, unless the user moved it meanwhile.
    if (focused && [null, document.body, button].includes(document.activeElement)) {
      document.getElementById("paired-title").focus();
    }
  } else {
    const error = await readJson(response);
    showMessage("paired-error", textFor(RemoveErrors, error && error.error, ErrorFallback));
  }
  await refresh();
}

// The lines after "Turn all off": each machine that isn't off by name, or that all are.
function offLines(data) {
  const answers = (data && Array.isArray(data.workers) ? data.workers : [])
    .filter(worker => worker && typeof worker.id === "string" && WorkerId.test(worker.id));
  if (answers.length === 0) {
    return [MachineTexts.allOffFailed];
  }
  const names = shownNames(answers);
  const lines = answers.map((worker, index) => worker.result === "off" ? ""
    : names[index] + textFor(OffResults, worker.result, OffFallback) + MachineTexts.stillStarts)
    .filter(line => line !== "");
  return lines.length === 0 ? [MachineTexts.allOff] : lines;
}

// Takes "All machines are off." (line, as it was when a load of machine started) away once that load shows that machine
// is on. A machine that is away may show its state from before the tap, so it doesn't count.
function clearAllOff(line, machine, limits) {
  const state = limits && limits.headline ? limits.headline.state : "";
  if (line !== null && line.isConnected && machine.connected && state !== "off"
      && textFor(LimitStates, state, null) !== null) {
    line.remove();
  }
}

async function turnAllOff() {
  const button = document.getElementById("all-off-button");
  const note = document.getElementById("all-off-note");
  button.dataset.off = "yes";
  button.disabled = true;
  note.replaceChildren(element("p", "", MachineTexts.turningOff));
  let data = null;
  try {
    const response = await authFetch(AllOffRoute, postOptions({}));
    data = response.ok ? await readJson(response) : null;
  } catch {
    data = null;
  }
  delete button.dataset.off;
  button.disabled = confirming;
  const lines = offLines(data).map(line => element("p", "", line));
  note.replaceChildren(...lines);
  allOffLine = lines[0].textContent === MachineTexts.allOff ? lines[0] : null;
  for (const worker of data && Array.isArray(data.workers) ? data.workers : []) {
    const machine = machines.find(one => worker && one.id === worker.id);
    if (machine && worker.result === "off") {
      part(machine, "enabled").checked = false;
      if (machine.settings !== null) {
        machine.settings.enabled = false;
      }
    }
  }
  for (const machine of machines) {
    machine.again = true;
  }
  await refresh();
}

// --- Limits panel ---

function isNumber(value) {
  return typeof value === "number" && Number.isFinite(value);
}

// "$40.13"; a threshold drops a trailing ".00" ("$40").
function formatMoney(value, threshold) {
  const text = value.toFixed(2);
  return "$" + (threshold && text.endsWith(".00") ? text.slice(0, -3) : text);
}

// A brake reason's value or threshold in its unit, or "" when there is none.
function formatLimit(reason, value, threshold) {
  if (!isNumber(value)) {
    return "";
  }
  switch (textFor(LimitUnits, reason, "none")) {
    case "percent":
      return Math.round(value) + "%";
    case "money":
      return formatMoney(value, threshold);
    case "count":
      return String(Math.round(value));
    default:
      return "";
  }
}

// Local short weekday and HH:MM ("Sat 08:44"), or "".
function formatUntil(value) {
  if (typeof value !== "string") {
    return "";
  }
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return "";
  }
  const day = date.toLocaleDateString([], { weekday: "short" });
  const hours = String(date.getHours()).padStart(2, "0");
  const minutes = String(date.getMinutes()).padStart(2, "0");
  return day + " " + hours + ":" + minutes;
}

// "$40.13 of $40", "42% of 60%", or "" when the reason has no value.
function limitAmount(reason, value, threshold) {
  const current = formatLimit(reason, value, false);
  if (!current) {
    return "";
  }
  const limit = formatLimit(reason, threshold, true);
  return limit ? current + LimitTexts.of + limit : current;
}

function renderLimitsHeadline(machine, headline) {
  const node = part(machine, "limits-headline");
  const state = headline && typeof headline.state === "string" ? headline.state : "";
  let text = textFor(LimitStates, state, LimitTexts.unknown);
  if (state === "brake") {
    const amount = limitAmount(headline.reason, headline.value, headline.threshold);
    const until = formatUntil(headline.until);
    text += textFor(LimitBrakes, headline.reason, Fallback) + (amount ? " " + amount : "")
      + (until ? LimitTexts.until + until : "");
  }
  node.textContent = text;
  node.classList.toggle("limits-ready", state === "ready");
  node.classList.toggle("warn", state !== "ready" && state !== "running" && state !== "off");
}

function renderLimitsBrakes(machine, brakes) {
  const list = part(machine, "limits-brakes");
  list.replaceChildren();
  for (const brake of Array.isArray(brakes) ? brakes : []) {
    if (!brake || !Object.prototype.hasOwnProperty.call(LimitBrakes, brake.reason)) {
      continue;
    }
    const amount = limitAmount(brake.reason, brake.value, brake.threshold);
    const until = formatUntil(brake.until);
    let text = LimitBrakes[brake.reason] + ": ";
    if (brake.reason === "rate_limited") {
      text += brake.holding === true ? LimitTexts.reached : LimitTexts.notReached;
    } else {
      text += amount || LimitTexts.noData;
      if (brake.holding === true) {
        text += LimitTexts.holds;
      }
    }
    if (brake.holding === true && until) {
      text += LimitTexts.until + until;
    }
    const item = element("li", brake.holding === true ? "warn" : "", text);
    list.append(item);
  }
}

function blockerText(blocker) {
  const code = blocker && typeof blocker.code === "string" ? blocker.code : "";
  const text = textFor(LimitBlockers, code, null);
  if (text === null) {
    return null;
  }
  switch (code) {
    case "update_lock":
      return text + textFor(LockHolders, blocker.reason, Fallback);
    case "root_error":
      return (rootLabel(blocker.root) || Fallback) + text + textFor(StatusErrors, blocker.reason, ErrorFallback);
    case "skipped": {
      const label = rootLabel(blocker.root);
      return text + (label ? label + " · " : "") + capped(blocker.project, 64) + ": "
        + textFor(SkipReasons, blocker.reason, Fallback);
    }
    default:
      return text;
  }
}

function renderLimitsBlockers(machine, blockers) {
  const list = part(machine, "limits-blockers");
  list.replaceChildren();
  for (const blocker of Array.isArray(blockers) ? blockers : []) {
    const text = blockerText(blocker);
    if (text !== null) {
      list.append(element("li", "", text));
    }
  }
  list.hidden = list.childElementCount === 0;
}

// A failed load: no stale "Ready", only a fixed text and empty lists.
function renderLimitsFailed(machine) {
  const node = part(machine, "limits-headline");
  node.textContent = LimitTexts.stale;
  node.classList.remove("limits-ready", "warn");
  renderLimitsBrakes(machine, []);
  renderLimitsBlockers(machine, []);
}

function renderLimits(machine, limits) {
  renderLimitsHeadline(machine, limits && limits.headline);
  renderLimitsBrakes(machine, limits && limits.brakes);
  renderLimitsBlockers(machine, limits && limits.blockers);
}

// Remembers why a load of machine was refused: its worker isn't connected, or the server doesn't know which one is meant.
async function noteRefusal(machine, response) {
  const error = await readJson(response);
  const code = error && error.error;
  if (code === "worker_not_running") {
    machine.missing = true;
  } else if (code === "worker_required" || code === "unknown_worker") {
    machine.unlisted = true;
  }
}

async function loadLimits(machine) {
  const offLine = allOffLine;
  let response;
  try {
    response = await authFetch(LimitsRoute + workerQuery(machine), { cache: "no-store" });
  } catch {
    renderLimitsFailed(machine);
    return false;
  }
  if (!response.ok) {
    await noteRefusal(machine, response);
    renderLimitsFailed(machine);
    return false;
  }
  const limits = await readJson(response);
  renderLimits(machine, limits);
  clearAllOff(offLine, machine, limits);
  return true;
}

async function loadStatus(machine) {
  let response;
  try {
    response = await authFetch(StatusRoute + workerQuery(machine), { cache: "no-store" });
  } catch {
    return false;
  }
  if (!response.ok) {
    await noteRefusal(machine, response);
    return false;
  }
  renderStatus(machine, await readJson(response));
  return true;
}

// --- PR list ---

function shortSha(sha) {
  return sha.slice(0, ShortSha);
}

// A round with no problem but nits, as /api/prs marks it; the count is checked again before it is shown.
function nitsOnly(round) {
  return Boolean(round) && round.clean !== true && round.nitsOnly === true
    && Number.isInteger(round.nits) && round.nits >= 1 && round.nits <= MaxNits;
}

// The nit line of a nit-only round the user can merge, or that merges on its own (mergesAlone), from fixed
// texts and the checked count only.
function nitsText(pr) {
  const actions = Array.isArray(pr.actions) ? pr.actions : [];
  if (!nitsOnly(pr.round)) {
    return "";
  }
  if (actions.includes("merge")) {
    return pr.round.nits === 1 ? Texts.oneNit : String(pr.round.nits) + Texts.manyNits;
  }
  if (pr.mergesAlone === true) {
    return pr.round.nits === 1 ? Texts.oneNitAlone : String(pr.round.nits) + Texts.manyNitsAlone;
  }
  return "";
}

function roundText(round) {
  if (!round) {
    return Texts.noRound;
  }
  const parts = [
    Texts.round + String(round.k),
    round.clean === true ? Texts.clean : nitsOnly(round) ? Texts.onlyNits : Texts.notClean,
    round.current === true ? Texts.current : Texts.outdated,
    round.tests === null || round.tests === undefined
      ? Texts.testsUnknown
      : Texts.tests + textFor(TestResults, round.tests, Fallback),
  ];
  if (round.mergeable === true) {
    parts.push(Texts.mergeable);
  } else if (round.mergeable === false) {
    parts.push(Texts.notMergeable);
  } else {
    parts.push(Texts.mergeableUnknown);
  }
  return parts.join(" · ");
}

function runText(run) {
  if (!run) {
    return "";
  }
  if (!run.endedAt) {
    return Texts.running + formatTime(run.startedAt);
  }
  const parts = [Texts.lastRun + formatTime(run.endedAt), textFor(RunResults, run.result, Fallback)];
  if (typeof run.costUsd === "number" && Number.isFinite(run.costUsd)) {
    parts.push("$" + run.costUsd.toFixed(2));
  }
  return parts.join(" · ");
}

// Posts a tap to its route: only the rendered row's root, project, number and head (Consent adds consent: true, Review
// consent: false). The address names the row's machine.
function sendRequest(action, body, machine) {
  const options = {
    method: "POST",
    cache: "no-store",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  };
  if (action === "merge") {
    return authFetch(MergeRoute + workerQuery(machine), options);
  }
  if (action === "cancel") {
    return authFetch(CancelRoute + workerQuery(machine), options);
  }
  return authFetch(ReviewRoute + workerQuery(machine), options);
}

// True for the PR the user just tapped on this machine, until its row shows the "requested" line, a new head or is gone.
function isSent(pr) {
  const sent = pr.machine.sent;
  return sent !== null && sent.root === pr.root && sent.project === pr.project && sent.number === pr.number
    && sent.headSha === pr.headSha;
}

function clearSentIfDone(machine, prs) {
  if (machine.sent === null) {
    return;
  }
  const match = prs.find(isSent);
  if (!match || match.request) {
    machine.sent = null;
  }
}

// True while no worker of machine is connected, as its last load said.
function isAway(machine) {
  return machine.missing || (remoteWorker && !machine.connected);
}

// What makes a tap a waiting one: a random id, by which it counts once, and the time of the tap.
function newWaiting() {
  return { id: toBase64Url(crypto.getRandomValues(new Uint8Array(32))), tappedAt: new Date(Date.now()).toISOString() };
}

// Sends a tap: a live one, or with waiting one that PRWatch keeps while the worker is away. A live tap without Face ID
// that finds no worker is sent again as a waiting one; a Cancel never waits.
async function tap(action, pr, faceId, waiting) {
  const machine = pr.machine;
  showMessage("machines-error", "");
  showPart(machine, "request-error", "");
  const body = { root: pr.root, project: pr.project, number: pr.number, headSha: pr.headSha };
  if (action === "consent") {
    body.consent = true;
  } else if (action === "review") {
    body.consent = false;
  }
  if (faceId) {
    body.faceId = faceId;
  }
  if (waiting) {
    body.waiting = waiting;
  }
  let response;
  let answer;
  try {
    response = await sendRequest(action, body, machine);
    answer = await readJson(response);
    if (!response.ok && answer && answer.error === "worker_not_running" && !faceId && !waiting && action !== "cancel") {
      body.waiting = newWaiting();
      response = await sendRequest(action, body, machine);
      answer = await readJson(response);
    }
  } catch {
    if (!tokenViewShown()) {
      showPart(machine, "request-error", NetworkError);
    }
    return;
  }
  if (!response.ok) {
    showPart(machine, "request-error", refusalText(textFor(RequestErrors, answer && answer.error, ErrorFallback)));
  } else if (!answer || answer.waiting !== true) {
    machine.sent = { root: pr.root, project: pr.project, number: pr.number, headSha: pr.headSha };
  }
  machine.again = true;
  await refresh();
}

// The hash that stands for this tap, from the tapped row's values; PasskeyRules.TapHash has the same.
async function tapHash(action, pr, machineId, challenge) {
  const text = ["PRWatch tap 1", action, machineId, pr.root, pr.project, String(pr.number), pr.headSha, challenge];
  return new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text.join("\n"))));
}

// The hash that stands for this waiting tap; PasskeyRules.WaitingTapHash has the same.
async function waitingTapHash(action, pr, machineId, waiting) {
  const text = ["PRWatch waiting tap 1", action, machineId, pr.root, pr.project, String(pr.number), pr.headSha,
    waiting.tappedAt, waiting.id];
  return new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text.join("\n"))));
}

// The hash that stands for this settings change, the exact text that is sent; PasskeyRules.SettingsHash has the same.
async function settingsHash(change, machineId, challenge) {
  const encoder = new TextEncoder();
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", encoder.encode(change)));
  const hex = Array.from(digest, byte => byte.toString(16).padStart(2, "0")).join("");
  const text = ["PRWatch settings 1", machineId, hex, challenge];
  return new Uint8Array(await crypto.subtle.digest("SHA-256", encoder.encode(text.join("\n"))));
}

// Has the device sign what hashOf gives for machine's id and challenge: { faceId } for the body, or { error } (from
// texts or errors) when nothing can be sent. refused marks an answer of the machine, after which the page loads again.
// While the worker is away there is no challenge: waitingHashOf then gives what to sign for a new { id, tappedAt },
// which comes back as waiting; without waitingHashOf nothing is signed.
// Unlike createPasskey it awaits the challenge before Face ID. That is deliberate (the hash it signs holds the
// challenge; tried in spike #133), so neither of the two is a bug.
async function signWith(machine, hashOf, texts, errors, waitingHashOf) {
  let response;
  let challenge;
  try {
    response = await authFetch(ChallengeRoute + workerQuery(machine), { method: "POST", cache: "no-store" });
    challenge = await readJson(response);
  } catch {
    return { error: tokenViewShown() ? "" : NetworkError };
  }
  if (!response.ok) {
    const code = challenge && challenge.error;
    return { refused: true, error: code === "worker_no_answer" ? texts.noAnswer
      : refusalText(textFor(errors, code, ErrorFallback)) };
  }
  const waiting = challenge && challenge.waiting === true ? newWaiting() : null;
  if (waiting !== null && !waitingHashOf) {
    return { refused: true, error: texts.away };
  }
  if (!challenge || typeof challenge.address !== "string" || !PageAddress.test(challenge.address)) {
    return { error: texts.failed };
  }
  // The passkeys belong to the machine's address, so no other page can use them.
  if (challenge.address !== location.origin) {
    return { error: texts.openAddress + challenge.address };
  }
  if (!canMakePasskeys()) {
    return { error: texts.noPasskeys };
  }
  try {
    const credential = await navigator.credentials.get({ publicKey: {
      rpId: location.hostname,
      challenge: waiting === null ? await hashOf(challenge.machine, challenge.challenge)
        : await waitingHashOf(challenge.machine, waiting),
      allowCredentials: challenge.credentials.map(id => ({ type: "public-key", id: fromBase64Url(id) })),
      userVerification: "required",
      timeout: RegisterSeconds * 1000,
    } });
    return { waiting: waiting, faceId: {
      challenge: waiting === null ? challenge.challenge : waiting.id,
      credentialId: toBase64Url(credential.rawId),
      authenticatorData: toBase64Url(credential.response.authenticatorData),
      clientDataJson: toBase64Url(credential.response.clientDataJSON),
      signature: toBase64Url(credential.response.signature),
    } };
  } catch (error) {
    return { error: error && error.name === "NotAllowedError" ? texts.notConfirmed : texts.failed };
  }
}

// Every control as it may be used now: while a tap or settings change is being confirmed, no action button, no switch,
// no "Turn all off" and nothing of the settings form.
function updateActions() {
  const buttons = [document.getElementById("all-off-button")];
  for (const bar of document.querySelectorAll(".pr-actions")) {
    buttons.push(...bar.querySelectorAll("button"));
  }
  for (const button of buttons) {
    button.disabled = confirming || button.dataset.off === "yes";
  }
  for (const machine of machines) {
    updateSwitch(machine);
  }
  document.getElementById("settings-machine").disabled = confirming;
  const form = document.getElementById("settings-form");
  for (const tag of ["input", "select", "button"]) {
    for (const control of form.querySelectorAll(tag)) {
      control.disabled = confirming;
    }
  }
}

// machine's switch is off limits while a change is on the way or, with several machines, before its settings are
// loaded.
function updateSwitch(machine) {
  part(machine, "enabled").disabled = confirming || machine.switching
    || (machine.nodes !== null && machine.settings === null);
}

// Runs act, which Face ID confirms, started at control: nothing else starts until it is done.
async function whileConfirming(control, act) {
  const focused = document.activeElement === control;
  disarm();
  confirming = true;
  updateActions();
  try {
    await act();
  } finally {
    confirming = false;
    updateActions();
    if (focused && control.isConnected && [null, document.body].includes(document.activeElement)) {
      control.focus();
    }
  }
}

// A tap that Face ID confirms: the first tap is enough.
function confirmTap(action, pr, button) {
  const machine = pr.machine;
  return whileConfirming(button, async () => {
    showMessage("machines-error", "");
    showPart(machine, "request-error", "");
    const signed = await signWith(machine, (id, challenge) => tapHash(action, pr, id, challenge), TapTexts,
      RequestErrors, action === "cancel" ? null : (id, waiting) => waitingTapHash(action, pr, id, waiting));
    if (signed.faceId) {
      await tap(action, pr, signed.faceId, signed.waiting);
      return;
    }
    showPart(machine, "request-error", signed.error);
    if (signed.refused === true) {
      machine.again = true;
      await refresh();
    }
  });
}

// A Review button starts over once this head has a run or a round.
function reviewLabel(pr) {
  const again = (pr.run && pr.run.current === true) || (pr.round && pr.round.current === true);
  return again ? Texts.reviewAgain : Texts.reviewNow;
}

// Merge on a release PR names the release, so the tap that ships it is never mistaken for an ordinary merge.
function actionLabel(action, release) {
  if (action === "merge") {
    return release === true ? Texts.mergeRelease : Texts.merge;
  }
  return action === "consent" ? Texts.consent : Texts.cancel;
}

// The second Merge tap on a release names the release too.
function confirmMerge(release) {
  return release === true ? Texts.confirmMergeRelease : Texts.confirmMerge;
}

function armedForPr(action, pr) {
  return armed !== null && armed.machine === pr.machine && armed.root === pr.root && armed.project === pr.project
    && armed.number === pr.number && armed.action === action;
}

function armedFor(action, pr) {
  return armedForPr(action, pr) && armed.headSha === pr.headSha && Date.now() < armed.until;
}

// Ends the armed window: clears the state and the timer, and redraws the button unarmed if it is still shown.
function disarm() {
  disarmControl();
  if (armTimer !== null) {
    clearTimeout(armTimer);
    armTimer = null;
  }
  if (armed !== null && armedButton !== null && armedButton.isConnected) {
    const label = actionLabel(armed.action, armed.release);
    const head = shortSha(armed.headSha);
    armedButton.classList.remove("armed");
    delete armedButton.dataset.armed;
    armedButton.textContent = label + " · " + head;
  }
  armed = null;
  armedButton = null;
}

// Ends the armed window of Remove or "Turn all off": its first label is back. Its warning stays, because 5 s are short
// for reading it.
function disarmControl() {
  if (armedControl === null) {
    return;
  }
  const control = armedControl;
  armedControl = null;
  clearTimeout(control.timer);
  control.button.classList.remove("armed");
  control.button.textContent = control.label;
}

// Empties note if it still holds the warning of askFirst, and not an answer.
function clearWarning(note) {
  if (note.warning && note.warning.isConnected) {
    note.replaceChildren();
  }
}

// Makes button act on its second tap within ArmSeconds; the first one shows confirm on it and the warning in note.
function askFirst(button, note, confirm, warning, act) {
  const label = button.textContent;
  button.addEventListener("click", () => {
    if (armedControl !== null && armedControl.button === button && Date.now() < armedControl.until) {
      disarm();
      clearWarning(note);
      act();
      return;
    }
    disarm();
    button.classList.add("armed");
    button.textContent = confirm;
    note.warning = element("p", "", warning());
    note.replaceChildren(note.warning);
    armedControl = { button: button, label: label, note: note, until: Date.now() + ArmSeconds * 1000,
      timer: setTimeout(disarm, ArmSeconds * 1000) };
  });
}

function actionButton(action, pr) {
  const head = shortSha(pr.headSha);
  const label = action === "review" ? reviewLabel(pr) : actionLabel(action, pr.release);
  const button = element("button", "action action-" + action, label + " · " + head);
  button.type = "button";
  if (pr.faceId === true && armedForPr(action, pr)) {
    // Face ID stands in for the second tap.
    disarm();
  }
  const confirm = action === "consent" ? Texts.confirmConsent : action === "merge" ? confirmMerge(pr.release) : "";
  if (confirm && armedFor(action, pr)) {
    // A refresh inside the armed window draws the button armed again.
    button.dataset.armed = "yes";
    button.classList.add("armed");
    button.textContent = confirm + head;
    armedButton = button;
  } else if (confirm && armedForPr(action, pr)) {
    // A new head (or an ended window): the armed state never carries over.
    disarm();
  }
  button.addEventListener("click", () => {
    if (confirming) {
      return;
    }
    if (pr.faceId === true) {
      confirmTap(action, pr, button);
      return;
    }
    // Review and Cancel send on one tap.
    if (confirm === "") {
      button.disabled = true;
      tap(action, pr);
      return;
    }
    // Consent and Merge need a second tap that names the head, within ArmSeconds of the first.
    if (!armedFor(action, pr)) {
      disarm();
      armed = { machine: pr.machine, root: pr.root, project: pr.project, number: pr.number, action: action,
        headSha: pr.headSha, release: pr.release === true, until: Date.now() + ArmSeconds * 1000 };
      armedButton = button;
      button.dataset.armed = "yes";
      button.classList.add("armed");
      button.textContent = confirm + head;
      armTimer = setTimeout(disarm, ArmSeconds * 1000);
      return;
    }
    armed = null;
    armedButton = null;
    if (armTimer !== null) {
      clearTimeout(armTimer);
      armTimer = null;
    }
    button.disabled = true;
    tap(action, pr);
  });
  return button;
}

// A valid job id, else null.
function jobId(value) {
  return typeof value === "string" && JobId.test(value) ? value : null;
}

// The rework command, rebuilt from the job id and compared with the server's: never free text.
function reworkCommand(rework) {
  if (!rework || typeof rework !== "object") {
    return null;
  }
  const job = jobId(rework.job);
  if (job === null) {
    return null;
  }
  const command = "/factory rework " + job + " --from-pr";
  return rework.command === command ? command : null;
}

// The Copy button: shown only when the browser has a clipboard; it copies the rework command and nothing else.
function copyButton(command) {
  if (!navigator.clipboard || typeof navigator.clipboard.writeText !== "function") {
    return null;
  }
  const button = element("button", "action action-copy", Texts.copy);
  button.type = "button";
  // "Copied" or "Copy failed" is read out by screen readers.
  button.ariaLive = "polite";
  button.addEventListener("click", () => {
    navigator.clipboard.writeText(command).then(
      () => { button.textContent = Texts.copied; },
      () => { button.textContent = Texts.copyFailed; });
  });
  return button;
}

// At most one outcome label: needs rework, else (only for a current round) reviews reused or full review with
// each reason on its own line.
function outcomeNodes(pr) {
  const command = reworkCommand(pr.rework);
  if (command !== null) {
    const box = element("div", "pr-outcome pr-rework");
    box.append(element("p", "chip chip-rework", Texts.needsRework));
    const line = element("p", "pr-command");
    line.append(element("code", "", command));
    const copy = copyButton(command);
    if (copy !== null) {
      line.append(copy);
    }
    box.append(line);
    return [box];
  }
  const round = pr.round;
  if (!round || round.current !== true || !round.reuse || typeof round.reuse !== "object") {
    return [];
  }
  if (round.reuse.reused === true) {
    return [element("p", "pr-outcome chip chip-reused", Texts.reviewsReused)];
  }
  if (round.reuse.reused === false) {
    const box = element("div", "pr-outcome");
    box.append(element("p", "chip chip-full", Texts.fullReview));
    const reasons = Array.isArray(round.reuse.reasons) ? round.reuse.reasons : [];
    for (const reason of reasons.slice(0, MaxReuseReasons)) {
      if (typeof reason === "string") {
        box.append(element("p", "pr-reuse-reason", capped(reason, MaxReason)));
      }
    }
    return [box];
  }
  return [];
}

// What happens after a failed review: nothing to say while a request waits or the base is refused.
function failedNext(pr) {
  if (pr.baseRefused === true || (pr.request && pr.requestUnused !== true && !pr.requestExpired)) {
    return "";
  }
  return pr.run.willRetry === true ? Texts.retries : Texts.waitsForTap;
}

// The base line of a refused PR: the rule of its root kind, never the base's own name.
function baseRefusedText(pr) {
  if (pr.root === "game") {
    return BaseRefusedGame;
  }
  return BaseRefusedProject;
}

// The kept tap of this pull request, or undefined.
function waitingTapOf(pr) {
  return pr.machine.waitingTaps.find(one => one.root === pr.root && one.project === pr.project
    && one.number === pr.number);
}

// What became of a tap kept for machine: it waits (for the worker, or for its next good poll), it expired, or why the
// worker refused it.
function waitingTapText(machine, one) {
  const name = `Your ${WaitingNames[one.action]} tap for commit ${shortSha(one.commit)}`;
  if (one.state === "waiting") {
    const until = formatUntil(one.expiresAt);
    const end = until ? " until " + until : "";
    return isAway(machine)
      ? `${name} is waiting for the review worker${end}.`
      : `${name} is waiting${end}. It counts after the next successful check of GitHub, while PRWatch is on.`;
  }
  if (one.state === "expired") {
    return `${name} expired after 24 hours. Tap again if you still want it.`;
  }
  if (one.error === "tap_used") {
    return `${name} ${UsedTap}`;
  }
  return `${name} didn't start anything: ${textFor(EndedTaps, one.error, EndedFallback)}`;
}

// The kept taps whose pull request has no row, as after a restart of the page server, or null without one.
function tapsWithoutRow(machine, prs) {
  const lost = machine.waitingTaps.filter(one => !prs.some(pr => waitingTapOf(pr) === one));
  if (lost.length === 0) {
    return null;
  }
  const section = element("section", "pr-project");
  const heading = element("h2", "", Texts.keptTaps);
  if (machine.nodes !== null) {
    heading.ariaLevel = InnerLevel;
  }
  const list = element("ul", "pr-list");
  for (const one of lost) {
    const row = element("li", "pr");
    row.append(element("p", "pr-head", `${rootLabel(one.root)} · ${capped(one.project, 64)} · #${one.number}`));
    row.append(element("p", "pr-tap", waitingTapText(machine, one)));
    list.append(row);
  }
  section.append(heading, list);
  return section;
}

function prRow(pr) {
  const row = element("li", "pr");
  const head = element("p", "pr-head");
  const number = "#" + String(pr.number);
  const title = capped(pr.title, MaxTitle);
  if (typeof pr.url === "string" && PullUrl.test(pr.url) && pr.url.endsWith("/pull/" + String(pr.number))) {
    const link = element("a", "pr-link", number + " " + title);
    link.href = pr.url;
    link.rel = "noopener noreferrer";
    link.target = "_blank";
    head.append(link);
  } else {
    head.append(element("span", "pr-link", number + " " + title));
  }
  row.append(head);

  const meta = element("p", "pr-meta");
  meta.append(element("span", "chip chip-root", rootLabel(pr.root)));
  meta.append(element("span", "", Texts.by + capped(pr.author, MaxAuthor)));
  meta.append(element("span", pr.trusted === true ? "chip chip-trusted" : "chip chip-untrusted",
    pr.trusted === true ? Texts.trusted : Texts.untrusted));
  if (pr.stage) {
    meta.append(element("span", "chip chip-stage", textFor(Stages, pr.stage, Fallback)));
  }
  row.append(meta);

  const job = jobId(pr.job);
  if (job !== null) {
    row.append(element("p", "pr-job", Texts.job + job));
  }

  const round = element("p", "pr-round");
  round.append(element("span", "", roundText(pr.round)));
  if (pr.release === true) {
    round.append(element("span", "chip chip-release", Texts.release));
  }
  if (pr.round && pr.round.clean === true && pr.round.current === true) {
    round.classList.add("good");
  }
  row.append(round);
  const nits = nitsText(pr);
  if (nits) {
    row.append(element("p", "pr-nits", nits));
  }
  row.append(...outcomeNodes(pr));

  const run = runText(pr.run);
  if (run) {
    row.append(element("p", "pr-run", run));
  }
  if (pr.run && pr.run.failed === true) {
    row.append(element("p", "pr-failed", Texts.reviewFailed + failedNext(pr)));
    if (typeof pr.run.reason === "string") {
      row.append(element("p", "pr-reason", Texts.reason + capped(pr.run.reason, MaxReason)));
    }
  }
  if (pr.baseRefused === true) {
    row.append(element("p", "pr-base", baseRefusedText(pr)));
  }
  if (showsWaiting(pr)) {
    row.append(element("p", "pr-waiting", waitingText(pr)));
  }
  const brakeWait = brakeWaitText(pr.brakeWait);
  if (pr.requestExpired) {
    row.append(element("p", "pr-request", textFor(ExpiredTaps, pr.requestExpired, Fallback)));
  } else if (pr.request && pr.baseRefused === true && pr.request !== "cancel") {
    // The base line says why this request starts nothing.
  } else if (pr.request && brakeWait) {
    row.append(element("p", "pr-request pr-brake", brakeWait));
  } else if (pr.request && pr.requestUnused === true) {
    row.append(element("p", "pr-request", RequestUnused));
  } else if (pr.request) {
    row.append(element("p", "pr-request", textFor(Requests, pr.request, Fallback)));
  } else if (isSent(pr)) {
    row.append(element("p", "pr-sent", Texts.sent));
  }
  const kept = waitingTapOf(pr);
  if (kept) {
    row.append(element("p", "pr-tap", waitingTapText(pr.machine, kept)));
  }

  // The page server keeps one tap for each pull request while the worker is away, and a Cancel never.
  const isKept = kept !== undefined && kept.state === "waiting" && isAway(pr.machine);
  const actions = (Array.isArray(pr.actions) ? pr.actions : []).filter(action => !isKept || action === "cancel");
  if (actions.length > 0) {
    const bar = element("div", "pr-actions");
    for (const action of ["consent", "review", "merge", "cancel"]) {
      if (actions.includes(action)) {
        const button = actionButton(action, pr);
        if (pr.noActions === true) {
          button.dataset.off = "yes";
        }
        button.disabled = confirming || pr.noActions === true;
        bar.append(button);
      }
    }
    row.append(bar);
  }
  return row;
}

function renderPrs(machine, body) {
  const list = part(machine, "prs");
  list.replaceChildren();
  const prs = (body && Array.isArray(body.prs) ? body.prs : [])
    .filter(pr => pr && rootLabel(pr.root) !== null && typeof pr.project === "string" && Number.isInteger(pr.number)
      && typeof pr.headSha === "string" && Sha.test(pr.headSha))
    .map(pr => ({ ...pr, machine: machine, faceId: body.faceId === true }));
  clearSentIfDone(machine, prs);
  if (machine.waitingError !== "") {
    list.append(element("p", "error", machine.waitingError));
  }
  const lost = tapsWithoutRow(machine, prs);
  if (lost !== null) {
    list.append(lost);
  }
  if (!body) {
    return;
  }
  const noActions = body.reviewsUnavailable === true;
  if (noActions) {
    list.append(element("p", "no-reviews", NoReviews));
    if (body.gameUnavailable === true) {
      list.append(element("p", "no-reviews", NoGame));
    }
  }
  if (prs.length === 0) {
    list.append(element("p", "empty", Texts.noPrs));
    return;
  }
  let group = null;
  let root = null;
  let project = null;
  for (const pr of prs) {
    if (pr.root !== root || pr.project !== project) {
      root = pr.root;
      project = pr.project;
      const section = element("section", "pr-project");
      const heading = element("h2", "", rootLabel(root) + " · " + capped(project, 64));
      if (machine.nodes !== null) {
        heading.ariaLevel = InnerLevel;
      }
      section.append(heading);
      group = element("ul", "pr-list");
      section.append(group);
      list.append(section);
    }
    group.append(prRow(noActions ? { ...pr, noActions: true } : pr));
  }
}

// The taps that are kept for machine. When they can't be loaded, the last ones stay.
async function loadWaitingTaps(machine) {
  let response;
  try {
    response = await authFetch(WaitingTapsRoute + workerQuery(machine), { cache: "no-store" });
  } catch {
    return;
  }
  const body = await readJson(response);
  if (response.ok && body && Array.isArray(body.taps)) {
    machine.waitingTaps = body.taps.filter(one => one && rootLabel(one.root) !== null && typeof one.project === "string"
      && Number.isInteger(one.number) && typeof one.commit === "string" && Sha.test(one.commit)
      && textFor(WaitingNames, one.action, null) !== null);
    machine.waitingError = "";
  } else if (body && body.error === "waiting_unreadable") {
    machine.waitingTaps = [];
    machine.waitingError = WaitingUnreadable;
  }
}

// The PRs of machine and the taps kept for it. Without a worker the last PRs stay, with the taps as they are now.
async function loadPrs(machine) {
  await loadWaitingTaps(machine);
  let response;
  try {
    response = await authFetch(PrsRoute + workerQuery(machine), { cache: "no-store" });
  } catch {
    return false;
  }
  if (!response.ok) {
    await noteRefusal(machine, response);
    if (machine.missing) {
      renderPrs(machine, machine.prsBody);
    }
    return false;
  }
  const body = await readJson(response);
  machine.prsBody = body;
  machine.settingsFaceId = Boolean(body) && body.settingsFaceId === true;
  renderPrs(machine, body);
  return true;
}

// --- Settings ---

function field(name) {
  return document.getElementById("field-" + name);
}

// The input of a root's field: field-roots-<kind>-<name>.
function rootField(kind, name) {
  return field("roots-" + kind + "-" + name);
}

function clearFieldErrors() {
  for (const name of Object.keys(SettingsFieldErrors)) {
    const node = document.getElementById("error-" + name);
    if (node) {
      showMessage("error-" + name, "");
    }
  }
  for (const kind of RootKinds) {
    for (const name of Object.keys(RootFieldErrors)) {
      showMessage("error-roots-" + kind + "-" + name, "");
    }
  }
  showMessage("settings-error", "");
}

function fillOptions(select, names, selected, emptyLabel) {
  select.replaceChildren();
  if (emptyLabel !== undefined) {
    const none = element("option", "", emptyLabel);
    none.value = "";
    select.append(none);
  }
  for (const name of Array.isArray(names) ? names : []) {
    if (typeof name !== "string") {
      continue;
    }
    const option = element("option", "", capped(name, 64));
    option.value = name;
    option.selected = Array.isArray(selected) ? selected.includes(name) : selected === name;
    select.append(option);
  }
}

// Shows a path as text: only the command on the worker's machine changes one.
function showPath(name, path) {
  document.getElementById("value-" + name).textContent =
    typeof path === "string" && path !== "" ? path : Texts.pathNotSet;
}

// Keeps machine's settings and shows them on its switch, and in the form only while it is the chosen one.
function showSettings(machine, view) {
  machine.settings = view;
  machine.settingsFailure = "";
  part(machine, "enabled").checked = view.enabled === true;
  updateSwitch(machine);
  if (machine === chosen) {
    if (loadedSettings === null) {
      showMessage("settings-status", "");
    }
    fillSettings(view);
    renderChanges();
  }
}

// Shows machine's settings in the form, or an empty one until they are loaded.
function choose(machine) {
  chosen = machine;
  clearFieldErrors();
  fillSettings(machine.settings === null ? {} : machine.settings);
  loadedSettings = machine.settings;
  renderChanges();
  showMessage("settings-status", several() && machine.settings === null ? Texts.loading : "");
  showSaveLabel();
}

function showSaveLabel() {
  document.getElementById("settings-save").textContent = several() ? Texts.saveOf + chosen.name : Texts.save;
}

function chooseFromList() {
  const id = document.getElementById("settings-machine").value;
  const machine = machines.find(one => one.id === id);
  if (machine && machine !== chosen) {
    choose(machine);
    if (machine.settings === null) {
      loadInTurn(machine);
    }
  }
}

function fillSettings(view) {
  loadedSettings = view;
  showPath("claudePath", view.claudePath);
  for (const name of NumberFields) {
    field(name).value = typeof view[name] === "number" ? String(view[name]) : "";
  }
  const roots = view.roots && typeof view.roots === "object" ? view.roots : {};
  for (const kind of RootKinds) {
    const root = Object.prototype.hasOwnProperty.call(roots, kind) && roots[kind] ? roots[kind] : {};
    showPath("roots-" + kind + "-path", root.path);
    for (const name of RootCheckFields) {
      rootField(kind, name).checked = root[name] === true;
    }
    fillOptions(rootField(kind, "projects"), root.knownProjects, root.projects);
    fillOptions(rootField(kind, "reviewerMode"), root.knownModes, root.reviewerMode, Texts.defaultMode);
    showMessage("effective-mode-" + kind,
      typeof root.effectiveMode === "string" ? Texts.effectiveMode + capped(root.effectiveMode, 64) : "");
  }
}

// The form's values; a number field without a number has null.
function formValues() {
  const values = {};
  for (const name of NumberFields) {
    const text = field(name).value.trim();
    const number = Number(text);
    values[name] = text === "" || !Number.isFinite(number) ? null : number;
  }
  values.roots = {};
  for (const kind of RootKinds) {
    const root = {};
    const projects = Array.from(rootField(kind, "projects").selectedOptions, option => option.value);
    root.projects = projects.length === 0 ? null : projects;
    for (const name of RootCheckFields) {
      root[name] = rootField(kind, name).checked;
    }
    const mode = rootField(kind, "reviewerMode").value;
    root.reviewerMode = mode === "" ? null : mode;
    values.roots[kind] = root;
  }
  return values;
}

// Marks the number fields without a number; true when there is one.
function markBadNumbers(values) {
  const bad = NumberFields.filter(name => values[name] === null);
  for (const name of bad) {
    showMessage("error-" + name, SettingsFieldErrors[name]);
  }
  return bad.length > 0;
}

// The one comparison of the form with the loaded settings, for the list above Save and for what Save sends: each field
// that differs, in the form's order, with its kind (null for a field of no root). A number field without a number is
// left out.
function changedFields(values) {
  const changed = [];
  const compare = (kind, name, was, value) => {
    const before = was === undefined ? null : was;
    if (JSON.stringify(value) !== JSON.stringify(before)) {
      changed.push({ kind: kind, name: name, before: before, after: value });
    }
  };
  const loaded = loadedSettings.roots && typeof loadedSettings.roots === "object" ? loadedSettings.roots : {};
  for (const kind of RootKinds) {
    const before = Object.prototype.hasOwnProperty.call(loaded, kind) && loaded[kind] ? loaded[kind] : {};
    for (const name of Object.keys(values.roots[kind])) {
      compare(kind, name, before[name], values.roots[kind][name]);
    }
  }
  for (const name of NumberFields.filter(one => values[one] !== null)) {
    compare(null, name, loadedSettings[name], values[name]);
  }
  return changed;
}

// The settings change that Save sends for these fields: only what changed.
function changeOf(changed) {
  const change = {};
  for (const one of changed.filter(item => item.kind === null)) {
    change[one.name] = one.after;
  }
  for (const one of changed.filter(item => item.kind !== null)) {
    change.roots = change.roots || {};
    change.roots[one.kind] = change.roots[one.kind] || {};
    change.roots[one.kind][one.name] = one.after;
  }
  return change;
}

// A setting's value as the list of changes shows it.
function changeText(name, value) {
  if (name === "projects") {
    return Array.isArray(value) ? capped(value.map(project => capped(project, 64)).join(", "), 1000)
      : ChangeTexts.everyProject;
  }
  if (name === "reviewerMode") {
    return typeof value === "string" ? capped(value, 64) : Texts.defaultMode;
  }
  if (RootCheckFields.includes(name)) {
    return value === true ? ChangeTexts.on : ChangeTexts.off;
  }
  return typeof value === "number" ? String(value) : ChangeTexts.notSet;
}

// Lists above Save what it would change, the old value and the new one; hidden when that is nothing.
function renderChanges() {
  const changed = loadedSettings === null || onWindows ? [] : changedFields(formValues());
  const labels = document.getElementById("settings-form").querySelectorAll("label");
  document.getElementById("settings-changes-list").replaceChildren(...changed.map(one => {
    const id = (one.kind === null ? field(one.name) : rootField(one.kind, one.name)).id;
    const label = Array.from(labels).find(node => node.htmlFor === id).textContent;
    return element("li", "", (one.kind === null ? "" : rootLabel(one.kind) + " · ") + label + ": "
      + changeText(one.name, one.before) + " → " + changeText(one.name, one.after));
  }));
  document.getElementById("settings-changes").hidden = changed.length === 0;
}

// The error line of a field name: a shared field, or roots.<kind>.<field> of a known kind and field; else null.
function errorFor(name) {
  if (typeof name !== "string") {
    return null;
  }
  if (Object.prototype.hasOwnProperty.call(SettingsFieldErrors, name) && document.getElementById("error-" + name)) {
    return { id: "error-" + name, text: SettingsFieldErrors[name] };
  }
  const parts = name.split(".");
  if (parts.length === 3 && parts[0] === "roots" && RootKinds.includes(parts[1])
    && Object.prototype.hasOwnProperty.call(RootFieldErrors, parts[2])) {
    return { id: "error-roots-" + parts[1] + "-" + parts[2], text: RootFieldErrors[parts[2]] };
  }
  return null;
}

// Shows why a settings change of machine wasn't saved: for Save (settings-error) in the form while that machine is
// still the chosen one, else at its switch.
function showChangeError(machine, messageId, text) {
  if (machine === chosen && messageId === "settings-error") {
    showMessage("settings-error", text);
  } else {
    showPart(machine, "switch-error", text);
  }
}

// Shows the fixed texts of a refused settings POST at machine.
async function showSettingsError(machine, response, messageId) {
  const error = await readJson(response);
  const code = error && error.error;
  const fields = error && Array.isArray(error.fields) ? error.fields : [];
  const inForm = machine === chosen;
  const text = code === "invalid_settings" && messageId === "settings-error" && !inForm
    ? InvalidElsewhere : refusalText(textFor(SettingsErrors, code, ErrorFallback));
  showChangeError(machine, messageId, text);
  if (code === "face_id_required") {
    // A device was registered since the last load, which then says so: the next tap signs.
    machine.again = true;
    await refresh();
    return;
  }
  if (code === "worker_required" || code === "unknown_worker") {
    await refresh();
    return;
  }
  if (code !== "invalid_settings") {
    return;
  }
  for (const name of fields) {
    const target = errorFor(name);
    if (name === "enabled" && messageId === "switch-error") {
      showPart(machine, "switch-error", SettingsFieldErrors.enabled);
    } else if (target && inForm) {
      showMessage(target.id, target.text);
    }
  }
}

// Whether a settings change of machine needs Face ID, as its last load said.
function needsFaceId(machine) {
  return machine.settingsFaceId && !onWindows;
}

// Sends changes to machine's worker, with isSigned as the exact text that Face ID confirmed. Returns the answer, or
// null when there is none: then why stands at messageId.
async function postSettings(machine, changes, isSigned, messageId) {
  const change = JSON.stringify(changes);
  let body = change;
  if (isSigned) {
    const signed = await signWith(machine, (id, challenge) => settingsHash(change, id, challenge), SettingsTapTexts,
      SettingsErrors);
    if (!signed.faceId) {
      showChangeError(machine, messageId, signed.error);
      if (signed.refused === true) {
        machine.again = true;
        await refresh();
      }
      return null;
    }
    body = JSON.stringify({ change: change, faceId: signed.faceId });
  }
  try {
    return await authFetch(SettingsRoute + workerQuery(machine), {
      method: "POST",
      cache: "no-store",
      headers: { "Content-Type": "application/json" },
      body: body,
    });
  } catch {
    if (!tokenViewShown()) {
      showChangeError(machine, messageId, NetworkError);
    }
    return null;
  }
}

async function saveSettings(event) {
  event.preventDefault();
  if (confirming) {
    return;
  }
  const machine = chosen;
  clearFieldErrors();
  showPart(machine, "switch-error", "");
  showMessage("machines-error", "");
  showMessage("settings-status", "");
  if (loadedSettings === null) {
    showMessage("settings-error", machine.settingsFailure || NetworkError);
    return;
  }
  const values = formValues();
  if (markBadNumbers(values)) {
    showMessage("settings-error", SettingsErrors.invalid_settings);
    return;
  }
  // Only the fields that changed are sent.
  const changed = changedFields(values);
  if (changed.length === 0) {
    showMessage("settings-status", Texts.noChanges);
    return;
  }
  const change = changeOf(changed);
  if (needsFaceId(machine)) {
    await whileConfirming(document.getElementById("settings-save"), () => sendSave(machine, change, true));
  } else {
    await sendSave(machine, change, false);
  }
}

async function sendSave(machine, change, isSigned) {
  const response = await postSettings(machine, change, isSigned, "settings-error");
  if (response === null) {
    return;
  }
  if (!response.ok) {
    await showSettingsError(machine, response, "settings-error");
    return;
  }
  const view = await readJson(response);
  if (view) {
    showSettings(machine, view);
  }
  if (machine === chosen) {
    showMessage("settings-status", Texts.saved);
  }
  await loadStatusAgain(machine);
}

// The switch posts only {"enabled": <bool>} to its own machine; on an error it flips back.
async function toggleEnabled(machine) {
  const control = part(machine, "enabled");
  const enabled = control.checked;
  if (confirming) {
    control.checked = !enabled;
    return;
  }
  if (machine === chosen) {
    clearFieldErrors();
  }
  showPart(machine, "switch-error", "");
  showMessage("machines-error", "");
  if (needsFaceId(machine)) {
    await whileConfirming(control, () => sendSwitch(machine, enabled, true));
  } else {
    await sendSwitch(machine, enabled, false);
  }
}

async function sendSwitch(machine, enabled, isSigned) {
  machine.switching = true;
  updateSwitch(machine);
  let response = null;
  try {
    response = await postSettings(machine, { enabled: enabled }, isSigned, "switch-error");
  } finally {
    machine.switching = false;
    updateSwitch(machine);
  }
  if (response === null || !response.ok) {
    part(machine, "enabled").checked = !enabled;
  }
  if (response === null) {
    return;
  }
  if (!response.ok) {
    await showSettingsError(machine, response, "switch-error");
    return;
  }
  const view = await readJson(response);
  if (view) {
    showSettings(machine, view);
  }
  await loadStatusAgain(machine);
}

// The status after a change. With several machines it takes its turn: each has one load open at a time.
async function loadStatusAgain(machine) {
  if (several()) {
    machine.again = true;
    await loadInTurn(machine);
  } else {
    await loadStatus(machine);
  }
}

// machine.settingsFailure says why the settings are not loaded yet ("" otherwise): the next good refresh then loads them.
async function loadSettings(machine) {
  let response;
  let view = null;
  try {
    response = await authFetch(SettingsRoute + workerQuery(machine), { cache: "no-store" });
    view = await readJson(response);
  } catch {
    settingsFailed(machine, NetworkError);
    return;
  }
  if (response.ok && view) {
    showSettings(machine, view);
    // A Save or switch tap refused for the missing worker no longer applies.
    const missing = [WorkerNotRunning, WorkerAway, SettingsTapTexts.away];
    if (machine === chosen && missing.includes(document.getElementById("settings-error").textContent)) {
      showMessage("settings-error", "");
    }
    if (missing.includes(part(machine, "switch-error").textContent)) {
      showPart(machine, "switch-error", "");
    }
  } else {
    settingsFailed(machine, textFor(SettingsErrors, view && view.error, NetworkError));
  }
}

// Notes why machine's settings didn't load. An empty form for one of several machines says that they aren't there yet.
function settingsFailed(machine, text) {
  machine.settingsFailure = text;
  if (several() && machine === chosen && machine.settings === null) {
    showMessage("settings-status", Texts.settingsNotLoaded);
  }
}

// --- Updates block ---

// A UTC time string of the given pattern, else null.
function updateTime(value) {
  return typeof value === "string" && UpdateTime.test(value) ? value : null;
}

function updateVersion(value) {
  return typeof value === "string" && UpdateVersion.test(value) ? value : null;
}

// The data folder path of a folder_not_private answer: an absolute path of at most 1024 characters with no control
// or format character, else null.
function updateFolder(value) {
  return typeof value === "string" && value.startsWith("/") && value.length <= 1024
    && !/[\p{Cc}\p{Cf}]/u.test(value) ? value : null;
}

// The value in single quotes for a POSIX shell, each ' written as '\''.
function shellQuote(value) {
  return "'" + value.replaceAll("'", "'\\''") + "'";
}

function renderInstalled(current) {
  const node = document.getElementById("updates-installed");
  if (current === "dev") {
    node.textContent = UpdateTexts.installedDev;
  } else if (updateVersion(current) !== null) {
    node.textContent = UpdateTexts.installed + current;
  } else {
    node.textContent = UpdateTexts.installedUnknown;
  }
}

// The three controls with the stored values; a refused settings.json (any value null) shows a fixed text and no
// controls.
function renderUpdateControls(autoUpdate, channel, interval) {
  const controls = document.getElementById("updates-controls");
  if (autoUpdate === null || channel === null || interval === null) {
    controls.hidden = true;
    showMessage("updates-error", UpdateTexts.settingsUnreadable);
    return;
  }
  showMessage("updates-error", "");
  const box = document.getElementById("auto-update");
  box.checked = autoUpdate;
  box.dataset.saved = String(autoUpdate);
  const channelSelect = document.getElementById("update-channel");
  channelSelect.value = channel;
  channelSelect.dataset.saved = channel;
  const intervalSelect = document.getElementById("update-interval");
  intervalSelect.value = String(interval);
  intervalSelect.dataset.saved = String(interval);
  controls.hidden = false;
}

// "Last checked" and the next check due (last check plus the chosen interval, with the note on the updater's
// 15-minute wake-ups), in the device's time zone.
function renderUpdateChecks(lastCheck) {
  const last = document.getElementById("updates-last-check");
  const next = document.getElementById("updates-next-check");
  const checkedAt = lastCheck === null ? null : new Date(lastCheck);
  if (checkedAt === null || Number.isNaN(checkedAt.getTime())) {
    last.textContent = UpdateTexts.notChecked;
    next.textContent = UpdateTexts.nextCheckUnknown + UpdateTexts.wakeNote;
    return;
  }
  last.textContent = UpdateTexts.lastChecked + formatTime(lastCheck);
  const minutes = Number(document.getElementById("update-interval").dataset.saved);
  if (!UpdateIntervals.includes(minutes)) {
    next.textContent = UpdateTexts.nextCheckUnknown + UpdateTexts.wakeNote;
    return;
  }
  const due = new Date(checkedAt.getTime() + minutes * 60 * 1000);
  next.textContent = UpdateTexts.nextCheck + formatTime(due.toISOString()) + "." + UpdateTexts.wakeNote;
}

// The last result as a fixed text per result and reason, with the versions only after the pattern check.
function updateResultText(data) {
  if (!data || data.state === "missing") {
    return data ? UpdateTexts.resultMissing : UpdateTexts.resultLoadFailed;
  }
  if (data.state === "folder_not_private") {
    const folder = updateFolder(data.folder);
    return folder !== null
      ? UpdateTexts.resultFolderNotPrivate + shellQuote(folder)
      : UpdateTexts.resultFolderNotPrivateUnknown;
  }
  if (data.state !== "ok") {
    return UpdateTexts.resultRefused;
  }
  const version = updateVersion(data.version);
  const run = updateTime(data.run);
  if (version === null || run === null) {
    return UpdateTexts.resultRefused;
  }
  const when = UpdateTexts.on + formatTime(run);
  if (data.result === "updated") {
    const previous = updateVersion(data.previous);
    if (previous === null) {
      return UpdateTexts.resultRefused;
    }
    return UpdateTexts.updated + version + UpdateTexts.updatedFrom + previous + UpdateTexts.updatedEnd + when + ".";
  }
  if (data.result === "update_failed") {
    return UpdateTexts.failed + version + UpdateTexts.failedTo + when
      + textFor(UpdateFailedReasons, data.reason, UpdateFailedFallback);
  }
  return UpdateTexts.resultRefused;
}

async function loadUpdateSettings() {
  let response;
  try {
    response = await authFetch(UpdateRoute, { cache: "no-store" });
  } catch {
    document.getElementById("updates-controls").hidden = true;
    renderInstalled(null);
    updateSettingsFailed = true;
    showMessage("updates-error", UpdateTexts.loadFailed);
    return;
  }
  const data = response.ok ? await readJson(response) : null;
  if (!data) {
    document.getElementById("updates-controls").hidden = true;
    renderInstalled(null);
    updateSettingsFailed = true;
    showMessage("updates-error", UpdateTexts.loadFailed);
    return;
  }
  updateSettingsFailed = false;
  renderInstalled(data.current);
  renderUpdateControls(
    typeof data.autoUpdate === "boolean" ? data.autoUpdate : null,
    data.channel === "stable" || data.channel === "develop" ? data.channel : null,
    UpdateIntervals.includes(data.updateInterval) ? data.updateInterval : null);
}

async function loadUpdateResult() {
  let data = null;
  try {
    const response = await authFetch(UpdateResultRoute, { cache: "no-store" });
    data = response.ok ? await readJson(response) : null;
  } catch {
    data = null;
  }
  const result = document.getElementById("updates-result");
  const lastCheckLine = document.getElementById("updates-last-check");
  const nextCheckLine = document.getElementById("updates-next-check");
  if (!data) {
    updateLastCheck = null;
    if (updateSettingsFailed) {
      lastCheckLine.textContent = "";
      nextCheckLine.textContent = "";
    } else {
      lastCheckLine.textContent = UpdateTexts.lastCheckFailed;
      nextCheckLine.textContent = "";
    }
    result.textContent = UpdateTexts.resultLoadFailed;
    return;
  }
  updateLastCheck = updateTime(data.lastCheck);
  if (updateSettingsFailed) {
    lastCheckLine.textContent = "";
    nextCheckLine.textContent = "";
  } else {
    renderUpdateChecks(updateLastCheck);
  }
  result.textContent = updateResultText(data);
}

// The settings first, so the next-due line knows the interval.
async function loadUpdates() {
  await loadUpdateSettings();
  await loadUpdateResult();
}

function postUpdateSettings(change) {
  return authFetch(UpdateSettingsRoute, {
    method: "POST",
    cache: "no-store",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(change),
  });
}

// Sends only {"autoUpdate": <bool>}; on any error the switch goes back to the saved state with a fixed text.
async function setAutoUpdate() {
  const input = document.getElementById("auto-update");
  const wanted = input.checked;
  const saved = input.dataset.saved === "true";
  input.disabled = true;
  showMessage("auto-update-error", "");
  try {
    const response = await postUpdateSettings({ autoUpdate: wanted });
    if (!response.ok) {
      throw new Error("status");
    }
    const data = await readJson(response);
    if (!data || data.autoUpdate !== wanted) {
      throw new Error("data");
    }
    input.dataset.saved = String(wanted);
  } catch {
    input.checked = saved;
    if (!tokenViewShown()) {
      const note = document.getElementById("auto-update-error");
      note.textContent = UpdateTexts.autoUpdateFailed;
      note.hidden = false;
    }
  } finally {
    input.disabled = false;
  }
}

// Sends only {"channel": "stable"|"develop"}; on any error the choice goes back to the saved one with a fixed text.
async function setUpdateChannel() {
  const select = document.getElementById("update-channel");
  const wanted = select.value;
  const saved = select.dataset.saved;
  select.disabled = true;
  showMessage("update-channel-error", "");
  try {
    const response = await postUpdateSettings({ channel: wanted });
    if (!response.ok) {
      throw new Error("status");
    }
    const data = await readJson(response);
    if (!data || data.channel !== wanted) {
      throw new Error("data");
    }
    select.dataset.saved = wanted;
  } catch {
    select.value = saved;
    if (!tokenViewShown()) {
      const note = document.getElementById("update-channel-error");
      note.textContent = UpdateTexts.channelFailed;
      note.hidden = false;
    }
  } finally {
    select.disabled = false;
  }
}

// Sends only {"updateInterval": <minutes>}; on any error the choice goes back to the saved one with a fixed text.
// A saved interval moves the next-due line.
async function setUpdateInterval() {
  const select = document.getElementById("update-interval");
  const wanted = Number(select.value);
  const saved = select.dataset.saved;
  select.disabled = true;
  showMessage("update-interval-error", "");
  try {
    const response = await postUpdateSettings({ updateInterval: wanted });
    if (!response.ok) {
      throw new Error("status");
    }
    const data = await readJson(response);
    if (!data || data.updateInterval !== wanted) {
      throw new Error("data");
    }
    select.dataset.saved = String(wanted);
    renderUpdateChecks(updateLastCheck);
  } catch {
    select.value = saved;
    if (!tokenViewShown()) {
      const note = document.getElementById("update-interval-error");
      note.textContent = UpdateTexts.intervalFailed;
      note.hidden = false;
    }
  } finally {
    select.disabled = false;
  }
}

// --- Face ID devices ---

const DeviceTexts = {
  setUp: "Set up:",
  none: "Not set up: no device is registered.",
  otherAddress: "Not set up: a device is registered only for another address of the page. Register it again.",
  unknownAddress: "Not set up: the devices below count only while the page's address they were registered for is set.",
  unreadable: "This machine can't read its list of devices (devices.json). Nothing can be registered until that file is corrected or removed there.",
  noAddress: "This machine doesn't know the page's address. To set it, for example to https://mac.example.ts.net:8443, run this command in PRWatch's repo folder on the worker's machine:",
  openAddress: "To register a device, open this page at ",
  noPasskeys: "This browser can't make passkeys. Open the page in Safari on your iPhone to register it.",
  registered: ", registered ",
  otherDevice: ", for another address: register it again",
  register: "Register this device",
  on: " on ",
  badName: "Use 1 to 40 letters, digits, spaces, dots, underscores or dashes, and no space at either end.",
  starting: "Asking the machine…",
  notConfirmed: "Not confirmed. Try again.",
  passkeyFailed: "This device couldn't make a passkey that PRWatch accepts.",
  codeFor: "Code for ",
  run: "Run this command in PRWatch's repo folder on the worker's machine, compare the code and say yes only if it is the same:",
  timeLeft: "Time left: ",
  done: " is registered.",
  ended: "This registration ended without a yes on the machine. To try again, tap Register. A passkey you don't use stays in the Passwords app until you delete it there.",
  nameTaken: "A device with this name is registered already. Use another name and tap Continue with Face ID, or "
    + "remove the old one on the machine first.",
};

// The fixed texts of the device routes' error codes.
const DeviceErrors = {
  not_on_windows: NoFaceId,
  no_address: DeviceTexts.noAddress + " " + AddressCommand,
  invalid_registration: "The machine refused this passkey. Nothing was registered. Tap Register to try again.",
  challenge_expired: "This registration is too old or was replaced by a newer one. Tap Register to try again.",
  name_taken: "A device with this name is registered already. Tap Register and use another name, or remove the old one first.",
  already_registered: "This device's passkey is registered on this machine already.",
  too_many_devices: "This machine has 20 devices, which is the most. Remove one there first.",
  devices_unreadable: DeviceTexts.unreadable,
  save_failed: "The machine could not save the registration. Tap Register to try again.",
  worker_not_running: WorkerNotRunning,
  worker_required: WorkerRequired,
  unknown_worker: UnknownWorker,
  worker_no_answer: "The review worker didn't answer. Tap Register to try again.",
};

// How long a registration may take, and how often the page asks meanwhile whether the machine has said yes.
const RegisterSeconds = 300;
const DeviceAskSeconds = 5;

// The registration that runs on this page, or null: its machine, the machine's challenge, the end by this page's own
// clock and, once the machine has the passkey, the device's name and the end the machine gave it.
let registration = null;
let registrationTimer = null;

function settingsOpen() {
  return document.getElementById("settings").open === true;
}

function canMakePasskeys() {
  return typeof PublicKeyCredential === "function" && Boolean(navigator.credentials) && Boolean(crypto.subtle);
}

function toBase64Url(buffer) {
  return toBase64(buffer).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function toBase64(buffer) {
  return btoa(Array.from(new Uint8Array(buffer), byte => String.fromCharCode(byte)).join(""));
}

function fromBase64Url(text) {
  return Uint8Array.from(atob(text.replace(/-/g, "+").replace(/_/g, "/")), char => char.charCodeAt(0));
}

// The 8 digits that the machine shows too, from this page's own values; PasskeyRules.Code has the same.
async function deviceCode(address, challenge, credentialId, publicKey, name) {
  const text = ["PRWatch device registration 1", address, challenge, credentialId, publicKey, name].join("\n");
  const hash = new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));
  const number = hash.slice(0, 6).reduce((sum, byte) => sum * 256 + byte, 0);
  return String(number % 100000000).padStart(8, "0");
}

// What the machine says about its devices: { state } or, when it says nothing, { failure }.
async function askDevices(machine) {
  let response;
  try {
    response = await authFetch(DevicesRoute + workerQuery(machine), { cache: "no-store" });
  } catch {
    return { failure: Texts.unreachable };
  }
  const body = await readJson(response);
  if (response.ok && body && Array.isArray(body.devices)) {
    return { state: body };
  }
  const code = body && body.error;
  return { failure: code === "worker_not_running" ? Texts.noWorkerData
    : code === "not_on_windows" ? DeviceErrors.not_on_windows : Texts.machineFailed };
}

async function loadDevices(machine) {
  if (machine.devicesLoading) {
    return;
  }
  machine.devicesLoading = true;
  try {
    const asked = registration;
    const loaded = await askDevices(machine);
    if (tokenViewShown()) {
      return;
    }
    machine.devices = loaded;
    renderDevices();
    if (asked !== null && asked === registration && asked.machine === machine && loaded.state) {
      checkRegistration(loaded.state);
    }
  } finally {
    machine.devicesLoading = false;
  }
}

// Only while Settings is open or a registration runs: nothing else on the page needs the devices.
async function loadAllDevices() {
  if (!settingsOpen() || !hasToken() || tokenViewShown()) {
    return;
  }
  renderDevices();
  await Promise.all(machines.map(loadDevices));
}

// One machine's row: its status, the names below it, a note on registering from here, a command for it, and whether
// a device can be registered. warn marks a status that is a problem on the machine.
function deviceLines(machine) {
  const only = (status, warn) => ({ status, warn, names: [], note: "", command: "", can: false });
  if (machine.devices === null) {
    return only(Texts.loading, false);
  }
  const state = machine.devices.state;
  if (!state) {
    return only(machine.devices.failure, false);
  }
  if (state.unreadable) {
    return only(DeviceTexts.unreadable, true);
  }
  const devices = state.devices.filter(device => device && WorkerName.test(device.name));
  const known = typeof state.address === "string" && PageAddress.test(state.address);
  const row = only(devices.some(device => device.current) ? DeviceTexts.setUp
    : devices.length === 0 ? DeviceTexts.none
    : known ? DeviceTexts.otherAddress : DeviceTexts.unknownAddress, false);
  row.names = devices.map(device => device.name + DeviceTexts.registered + formatTime(device.registeredAt)
    + (device.current || !known ? "" : DeviceTexts.otherDevice));
  if (!known) {
    row.note = DeviceTexts.noAddress;
    row.command = AddressCommand;
  } else if (state.address !== location.origin) {
    row.note = DeviceTexts.openAddress + state.address;
  } else if (!canMakePasskeys()) {
    row.note = DeviceTexts.noPasskeys;
  } else {
    row.can = true;
  }
  return row;
}

function commandBlock(text) {
  const command = element("p", "path-command");
  command.append(element("code", "", text));
  return command;
}

// One row per machine; written only on a change, so a focused button stays.
function renderDevices() {
  const list = document.getElementById("devices-list");
  const rows = machines.map(machine => ({ name: several() ? machine.name : "", ...deviceLines(machine) }));
  const shown = JSON.stringify([machines.map(machine => machine.id), rows]);
  if (list.dataset.shown === shown) {
    return;
  }
  list.dataset.shown = shown;
  list.replaceChildren(...rows.map((row, index) => {
    const item = element("li", "devices-machine");
    if (row.name !== "") {
      item.append(element("p", "paired-name", row.name));
    }
    item.append(element("p", row.warn ? "status-line warn" : "devices-line", row.status));
    if (row.names.length > 0) {
      const names = element("ul", "devices-names");
      names.append(...row.names.map(name => element("li", "", name)));
      item.append(names);
    }
    if (row.note !== "") {
      item.append(element("p", "devices-line", row.note));
    }
    if (row.command !== "") {
      item.append(commandBlock(row.command));
    }
    if (row.can) {
      const button = element("button", "action",
        DeviceTexts.register + (row.name === "" ? "" : DeviceTexts.on + row.name));
      button.type = "button";
      button.addEventListener("click", () => startDevice(machines[index], button));
      item.append(button);
    }
    return item;
  }));
}

// Ends the registration on this page; text is its result for the status region, error the reason it failed.
function endRegistration(text, error) {
  registration = null;
  if (registrationTimer !== null) {
    clearInterval(registrationTimer);
    registrationTimer = null;
  }
  document.getElementById("device-form").hidden = true;
  showMessage("device-time", "");
  document.getElementById("device-note").replaceChildren(...(text === "" ? [] : [element("p", "", text)]));
  showMessage("device-error", error);
}

function deviceErrorText(body) {
  return refusalText(textFor(DeviceErrors, body && body.error, ErrorFallback));
}

// The first tap: fetches the challenge, so the second one can open Face ID directly.
async function startDevice(machine, button) {
  endRegistration(DeviceTexts.starting, "");
  const mine = { machine, challenge: null, endsAt: Date.now() + RegisterSeconds * 1000, name: "", expiresAt: null,
    busy: false, missed: false };
  registration = mine;
  button.disabled = true;
  let response;
  let body;
  try {
    response = await authFetch(StartDeviceRoute + workerQuery(machine), postOptions({}));
    body = await readJson(response);
  } catch {
    if (registration === mine) {
      endRegistration("", tokenViewShown() ? "" : NetworkError);
    }
    return;
  } finally {
    button.disabled = false;
  }
  if (registration !== mine) {
    return;
  }
  // The passkey belongs to the address that this page has; the machine must mean the same.
  if (!response.ok || !body || body.address !== location.origin) {
    endRegistration("", response.ok ? DeviceErrors.invalid_registration : deviceErrorText(body));
    return;
  }
  mine.challenge = body;
  document.getElementById("device-note").replaceChildren();
  document.getElementById("device-name-label").textContent = "Name of this device"
    + (several() ? DeviceTexts.on + machine.name : "");
  document.getElementById("device-form").hidden = false;
  document.getElementById("device-name").focus();
}

// Whether the machine's list, as last loaded, has name already, whatever its case. Asked before Face ID, because a
// passkey that the machine then refuses would stay unused in the Passwords app.
function nameTaken(machine, name) {
  const state = machine.devices && machine.devices.state;
  return Boolean(state) && state.devices.some(device =>
    device && typeof device.name === "string" && device.name.toLowerCase() === name.toLowerCase());
}

// The second tap. Nothing is awaited before create: Safari opens Face ID only directly in a tap.
async function createPasskey(event) {
  event.preventDefault();
  const mine = registration;
  if (mine === null || mine.challenge === null || mine.busy) {
    return;
  }
  const name = document.getElementById("device-name").value;
  if (!WorkerName.test(name) || name.trim() !== name) {
    showMessage("device-error", DeviceTexts.badName);
    return;
  }
  if (nameTaken(mine.machine, name)) {
    showMessage("device-error", DeviceTexts.nameTaken);
    return;
  }
  if (Date.now() >= mine.endsAt) {
    endRegistration("", DeviceErrors.challenge_expired);
    return;
  }
  showMessage("device-error", "");
  mine.busy = true;
  document.getElementById("device-create").disabled = true;
  try {
    let credential;
    try {
      credential = await navigator.credentials.create({ publicKey: passkeyOptions(mine.challenge) });
    } catch (error) {
      if (registration !== mine) {
        return;
      }
      if (error && error.name === "NotAllowedError") {
        showMessage("device-error", DeviceTexts.notConfirmed);
      } else {
        endRegistration("", error && error.name === "InvalidStateError"
          ? DeviceErrors.already_registered : DeviceTexts.passkeyFailed);
      }
      return;
    }
    if (registration === mine) {
      await sendPasskey(mine, name, credential);
    }
  } finally {
    mine.busy = false;
    document.getElementById("device-create").disabled = false;
  }
}

function passkeyOptions(challenge) {
  const name = WorkerName.test(challenge.machine) ? "PRWatch on " + challenge.machine : "PRWatch";
  return {
    rp: { id: location.hostname, name: "PRWatch" },
    user: { id: crypto.getRandomValues(new Uint8Array(32)), name, displayName: name },
    challenge: fromBase64Url(challenge.challenge),
    pubKeyCredParams: [{ type: "public-key", alg: -7 }],
    excludeCredentials: challenge.registered.map(id => ({ type: "public-key", id: fromBase64Url(id) })),
    authenticatorSelection: {
      authenticatorAttachment: "platform", residentKey: "required", userVerification: "required",
    },
    attestation: "none",
    timeout: RegisterSeconds * 1000,
  };
}

// Hands the passkey to the machine and shows the code that the machine's command must show too.
async function sendPasskey(mine, name, credential) {
  let sent;
  let code;
  try {
    sent = {
      name,
      credentialId: toBase64Url(credential.rawId),
      publicKey: toBase64(credential.response.getPublicKey()),
      algorithm: credential.response.getPublicKeyAlgorithm(),
      authenticatorData: toBase64Url(credential.response.getAuthenticatorData()),
      clientDataJson: toBase64Url(credential.response.clientDataJSON),
    };
    code = await deviceCode(location.origin, mine.challenge.challenge, sent.credentialId, sent.publicKey, name);
  } catch {
    if (registration === mine) {
      endRegistration("", DeviceTexts.passkeyFailed);
    }
    return;
  }
  let response;
  let body;
  try {
    response = await authFetch(RegisterDeviceRoute + workerQuery(mine.machine), postOptions(sent));
    body = await readJson(response);
  } catch {
    if (registration === mine) {
      endRegistration("", tokenViewShown() ? "" : NetworkError);
    }
    return;
  }
  if (registration !== mine) {
    return;
  }
  if (!response.ok || !body) {
    endRegistration("", response.ok ? ErrorFallback : deviceErrorText(body));
    return;
  }
  mine.name = name;
  mine.expiresAt = body.requestExpiresAt;
  document.getElementById("device-form").hidden = true;
  document.getElementById("device-note").replaceChildren(
    element("p", "", DeviceTexts.codeFor + name + (several() ? DeviceTexts.on + mine.machine.name : "") + ":"),
    element("p", "pairing-code", code.slice(0, 4) + " " + code.slice(4)),
    element("p", "", DeviceTexts.run), commandBlock(ConfirmCommand));
  showTimeLeft(mine);
  registrationTimer = setInterval(() => tickRegistration(mine), 1000);
}

// The time left stands outside the status region, which would read it out every second.
function showTimeLeft(mine) {
  const left = Math.max(0, Math.ceil((mine.endsAt - Date.now()) / 1000));
  showMessage("device-time", DeviceTexts.timeLeft + Math.floor(left / 60) + ":" + String(left % 60).padStart(2, "0"));
  return left;
}

async function tickRegistration(mine) {
  const left = showTimeLeft(mine);
  if (left % DeviceAskSeconds !== 0 && left > 0) {
    return;
  }
  await loadDevices(mine.machine);
  if (left === 0 && registration === mine && !mine.machine.devicesLoading) {
    endRegistration("", DeviceTexts.ended);
  }
}

// The registration is over once its device is listed, or once the machine doesn't have its request any more. The
// command removes the request just before it lists the device, so only a second answer without both ends it.
function checkRegistration(state) {
  const mine = registration;
  if (mine.expiresAt === null) {
    return;
  }
  if (state.devices.some(device => device.name === mine.name && device.current)) {
    endRegistration(mine.name + DeviceTexts.done, "");
  } else if (state.requestExpiresAt === mine.expiresAt) {
    mine.missed = false;
  } else if (mine.missed) {
    endRegistration("", DeviceTexts.ended);
  } else {
    mine.missed = true;
  }
}

// --- Loading and refresh ---

// The status, limits and PRs of machine: true when all three loaded. With several machines one after the other, so each
// has at most one load open.
async function loadMachine(machine) {
  machine.missing = false;
  machine.unlisted = false;
  const results = several()
    ? [await loadLimits(machine), await loadStatus(machine), await loadPrs(machine)]
    : await Promise.all([loadLimits(machine), loadStatus(machine), loadPrs(machine)]);
  return results.every(ok => ok);
}

// Why machine's data didn't load; "" while its connection line says that there is none.
function failedText(machine) {
  if (machine.missing && !remoteWorker) {
    return Texts.workerNotRunning;
  }
  if (machine.missing && machine.noData) {
    return "";
  }
  if (several()) {
    return Texts.machineFailed;
  }
  return machine.missing ? Texts.noWorkerData : Texts.unreachable;
}

// Loads one of several machines, unless its last load still runs. A change meanwhile (again) loads it once more.
async function loadInTurn(machine) {
  if (machine.loading) {
    return;
  }
  machine.loading = true;
  try {
    do {
      machine.again = false;
      const loaded = await loadMachine(machine);
      if (tokenViewShown()) {
        return;
      }
      if (machine.settings === null || machine.settingsFailure !== "") {
        await loadSettings(machine);
      }
      if (several()) {
        showPart(machine, "home-status", loaded ? "" : failedText(machine));
      }
    } while (machine.again && machines.includes(machine));
  } finally {
    machine.loading = false;
  }
}

// Loads the only machine: everything at once.
async function loadOnly(machine) {
  const first = machine.settings === null && machine.settingsFailure === "";
  const settings = first ? loadSettings(machine) : null;
  const loaded = await loadMachine(machine);
  if (machines.length === 1 && machines[0] === machine) {
    if (loaded) {
      showMessage("home-status", "");
    } else if (!tokenViewShown()) {
      showMessage("home-status", failedText(machine));
    }
  }
  await settings;
  if (!first && loaded && machine.settingsFailure !== "") {
    await loadSettings(machine);
  }
}

// Loads machine. When the server doesn't know which one is meant, the list of machines is loaded again, once.
async function loadAndRelist(machine) {
  await (several() ? loadInTurn(machine) : loadOnly(machine));
  if (!machine.unlisted) {
    machine.relisted = false;
  } else if (!machine.relisted) {
    machine.relisted = true;
    await refresh();
  }
}

async function refresh() {
  if (!hasToken() || tokenViewShown()) {
    return;
  }
  const reached = await loadConnection();
  if (!hasToken() || tokenViewShown()) {
    return;
  }
  // Overtaken by a newer refresh, which loads the machines.
  if (reached === null) {
    return;
  }
  if (several()) {
    showMessage("home-status", reached ? "" : Texts.unreachable);
  }
  await Promise.all([...machines.map(loadAndRelist), loadUpdateResult(), loadAllDevices()]);
}

function stopRefresh() {
  if (refreshTimer !== null) {
    clearInterval(refreshTimer);
    refreshTimer = null;
  }
}

function startRefresh() {
  stopRefresh();
  if (document.visibilityState === "visible") {
    refreshTimer = setInterval(refresh, RefreshSeconds * 1000);
  }
}

// Without a token, or on 401, token.js shows the token form.
async function loadHome() {
  if (!hasToken()) {
    showTokenView(false);
    return;
  }
  showHome();
  showMessage("home-status", Texts.loading);
  for (const machine of machines) {
    machine.settings = null;
    machine.settingsFailure = "";
  }
  // Before the first load is done: a machine that answers slowly doesn't hold up the refresh of the others.
  startRefresh();
  await Promise.all([refresh(), loadUpdates()]);
}

function onVisibilityChange() {
  if (document.visibilityState === "visible") {
    refresh();
    startRefresh();
  } else {
    stopRefresh();
    disarm();
  }
}

function registerServiceWorker() {
  if (!("serviceWorker" in navigator)) {
    return;
  }
  navigator.serviceWorker.register("/sw.js").catch(() => undefined);
}

document.getElementById("enabled").addEventListener("change", () => toggleEnabled(machines[0]));
document.getElementById("settings-machine").addEventListener("change", chooseFromList);
askFirst(document.getElementById("all-off-button"), document.getElementById("all-off-note"), MachineTexts.confirmAllOff,
  () => MachineTexts.warnAllOff, turnAllOff);
document.getElementById("settings-form").addEventListener("submit", saveSettings);
for (const type of ["input", "change"]) {
  document.getElementById("settings-form").addEventListener(type, renderChanges);
}
document.getElementById("auto-update").addEventListener("change", setAutoUpdate);
document.getElementById("update-channel").addEventListener("change", setUpdateChannel);
document.getElementById("update-interval").addEventListener("change", setUpdateInterval);
document.getElementById("settings").addEventListener("toggle", loadAllDevices);
document.getElementById("device-form").addEventListener("submit", createPasskey);
document.addEventListener("visibilitychange", onVisibilityChange);
onTokenSaved(loadHome);
registerServiceWorker();
loadHome();
