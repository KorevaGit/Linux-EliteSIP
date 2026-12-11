using System.Reflection;
using EliteSIP.App.PanelLine;
using EliteSIP.App.Platform;
using EliteSIP.App.Settings;

namespace EliteSIP.App.Core.Tests;

public sealed class UpdateOfferTests
{
    [Fact]
    public void Deferral_survives_reload_and_applies_only_to_the_same_release()
    {
        var path = Path.GetTempFileName();
        try
        {
            var settings = new AppSettings();
            using (var service = CreateService(settings, () => false, new Handoff()))
            {
                service.Offer();
                service.DismissOffer();
            }

            settings.Save(path);
            var reloaded = AppSettings.Load(path);
            var handoff = new Handoff();
            using var restarted = CreateService(reloaded, () => false, handoff);
            var offers = 0;
            restarted.ShowOffer = (version, _) => { if (version is not null) { offers++; } };

            restarted.Offer();
            Assert.Equal(0, offers);
            restarted.Offer(userInitiated: true);
            Assert.Equal(1, offers);

            SetVersion(restarted, new Version(9, 0, 1));
            restarted.Offer();
            Assert.Equal(2, offers);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Busy_line_hides_banner_and_blocks_install_if_a_call_arrives_after_the_offer()
    {
        var handoff = new Handoff();
        var busy = true;
        var ui = new Ui();
        using var service = CreateService(new AppSettings(), () => busy, handoff, ui);
        var offers = 0;
        service.ShowOffer = (version, _) => { if (version is not null) { offers++; } };

        service.Offer(userInitiated: true);
        Assert.Equal(0, offers);
        busy = false;
        ui.Timers[1].Fire();
        Assert.Equal(1, offers);
        busy = true;
        service.InstallNow();
        Assert.Equal(0, handoff.Requests);

        busy = false;
        ui.Timers[1].Fire();
        service.InstallNow();
        Assert.Equal(1, handoff.Requests);
    }

    [Fact]
    public void Call_end_delays_offer_and_install()
    {
        var handoff = new Handoff();
        var ui = new Ui();
        using var service = CreateService(new AppSettings(), () => false, handoff, ui);
        var visible = false;
        service.ShowOffer = (version, _) => visible = version is not null;

        service.Offer();
        Assert.True(visible);
        service.HideOfferForCall();
        service.CallEnded();
        service.InstallNow();

        Assert.False(visible);
        Assert.Equal(0, handoff.Requests);
        Assert.InRange(ui.Timers[1].Interval, TimeSpan.FromSeconds(14), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void Client_waits_for_updater_and_does_not_quit_on_an_incoming_call()
    {
        var handoff = new Handoff();
        var ui = new Ui();
        var busy = false;
        var quits = 0;
        using var service = CreateService(new AppSettings(), () => busy, handoff, ui);
        service.PrepareForRestart = () => quits++;

        service.InstallNow();
        ui.Timers[2].Fire();
        Assert.Equal(0, quits);

        busy = true;
        handoff.Ready = true;
        ui.Timers[2].Fire();
        Assert.Equal(0, quits);

        busy = false;
        ui.Timers[2].Fire();
        Assert.Equal(1, quits);
    }

    [Fact]
    public void Install_from_settings_starts_at_once_without_offer_on_the_panel()
    {
        var handoff = new Handoff();
        var ui = new Ui();
        var busy = false;
        var quits = 0;
        using var service = CreateService(new AppSettings(), () => busy, handoff, ui);
        var offers = 0;
        service.ShowOffer = (version, _) => { if (version is not null) { offers++; } };
        service.PrepareForRestart = () => quits++;

        service.CallEnded();
        service.InstallNow(fromSettings: true);
        Assert.Equal(1, handoff.Requests);
        Assert.Equal(0, offers);

        handoff.Ready = true;
        ui.Timers[2].Fire();
        Assert.Equal(1, quits);
    }

    [Fact]
    public void Install_from_settings_during_call_waits_for_hang_up_instead_of_offering()
    {
        var handoff = new Handoff();
        var ui = new Ui();
        var busy = true;
        var quits = 0;
        using var service = CreateService(new AppSettings(), () => busy, handoff, ui);
        var offers = 0;
        service.ShowOffer = (version, _) => { if (version is not null) { offers++; } };
        service.PrepareForRestart = () => quits++;

        service.InstallNow(fromSettings: true);
        Assert.Equal(1, handoff.Requests);
        Assert.Equal(0, offers);

        handoff.Ready = true;
        typeof(UpdateService).GetField("_handoffStartedAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency * 120);
        ui.Timers[2].Fire();
        Assert.Equal(0, quits);
        Assert.True(ui.Timers[2].IsEnabled);

        busy = false;
        ui.Timers[2].Fire();
        Assert.Equal(1, quits);
        Assert.Equal(0, offers);
    }

    private static UpdateService CreateService(AppSettings settings, Func<bool> busy, Handoff handoff, Ui? ui = null)
    {
        var service = new UpdateService(busy, _ => { }, () => { }, ui ?? new Ui(), handoff, settings.Maintenance, _ => { });
        SetVersion(service, new Version(9, 0, 0));
        typeof(UpdateService).GetField("_readyInstaller", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, "installer.deb");
        return service;
    }

    private static void SetVersion(UpdateService service, Version version) =>
        typeof(UpdateService).GetProperty("ReadyVersion", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, version);

    private sealed class Ui : IUiThread
    {
        public List<Timer> Timers { get; } = [];
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }

        public IUiTimer CreateTimer(TimeSpan interval)
        {
            var timer = new Timer { Interval = interval };
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class Timer : IUiTimer
    {
        public TimeSpan Interval { get; set; }
        public bool IsEnabled { get; private set; }
        public event EventHandler? Tick;
        public void Start() => IsEnabled = true;
        public void Stop() => IsEnabled = false;

        internal void Fire()
        {
            Assert.True(IsEnabled);
            Tick?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class Handoff : IUpdateHandoff
    {
        public string UpdatesDirectory => Path.GetTempPath();
        public int Requests { get; private set; }
        public bool Request(Version version, Action<string> log) { Requests++; return true; }
        public bool IsReadyToInstall() => Ready;
        internal bool Ready { get; set; }
    }
}
