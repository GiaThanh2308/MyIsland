namespace MyIsland.Modules.Remote;

/// <summary>
/// Remote Companion module (DefaultEnabled: false). Exposes the Tailscale-ready REST/WebSocket v1
/// bridge, one-time QR pairing, device revocation, and whitelisted file vault in Settings.
/// </summary>
public sealed class RemoteModule : INotchModule, IDisposable
{
    RemoteState? _state;
    RemoteService? _svc;

    public void Initialize(ModuleContext ctx)
    {
        var state = _state = new RemoteState();
        var svc = _svc = new RemoteService(ctx, state);

        ctx.SettingsSections.Register(new SettingsSectionDescriptor(
            "remote",
            "Remote Companion",
            "\uE975",
            44,
            () => RemoteSettingsSection.Create(svc, state, svc.IsReadOnly)));
    }

    public void Dispose() => _svc?.Dispose();
}
