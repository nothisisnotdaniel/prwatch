namespace PRWatch.Link;

/// <summary>The one way from the page side (<c>PRWatch.Page</c>) to the worker side, which keeps all that needs the
/// Mac: the factory roots, the processes, the settings, the status, the usage ledger and the update lock. Everything
/// that crosses it is one of the records in this namespace and has one JSON form (<see cref="LinkJson"/>). The worker
/// checks every command itself; the page's own checks count for nothing here. Between the two programs a call without an
/// answer throws <see cref="WorkerLinkException"/>.</summary>
internal interface IWorkerLink
{
    /// <summary>The worker's state, read at the call.</summary>
    public Task<WorkerState> GetStateAsync();

    /// <summary>Hands on a Review, Merge or Cancel tap: the worker checks it, writes the request file and notes the
    /// tap, or answers one of <see cref="RequestErrors.All"/> and writes nothing.</summary>
    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command);

    /// <summary>Hands on a settings change: the worker checks and saves it, or answers one of
    /// <see cref="SettingsErrors.All"/> and changes nothing.</summary>
    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command);

    /// <summary>Hands on a step of registering a device for Face ID: the worker gives a challenge, or checks the new
    /// passkey and leaves a request for the command <c>devices confirm</c> on its machine, or answers one of
    /// <see cref="DeviceErrors.All"/>. No device is trusted or removed by it.</summary>
    public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command);
}
