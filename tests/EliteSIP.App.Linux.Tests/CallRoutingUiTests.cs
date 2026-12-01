using Avalonia;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EliteSIP.AdminAccess;
using EliteSIP.App.Admin;
using EliteSIP.App.History;
using EliteSIP.App.Settings;
using EliteSIP.CallHistory;

namespace EliteSIP.App.Tests;

/// <summary>Фильтр входящих и автоперевод в окнах Linux — перенос Windows 1.0.10.</summary>
public sealed class CallRoutingUiTests
{
    [AvaloniaTheory]
    [InlineData(AdminIncomingPage.Filter)]
    [InlineData(AdminIncomingPage.Transfer)]
    public void Страницы_правил_умещаются_в_окно_без_ошибок_привязок(AdminIncomingPage page)
    {
        using var errors = new BindingErrors();
        var model = new AdministrationViewModel(new AppSettings(), new AdminAccessState());
        model.AddBaseFilter();
        model.AddFilterRule();
        model.AddTransferRule();
        var window = new AdministrationWindow(model) { Width = 740 };
        window.Show();
        try
        {
            model.Section = AdminSectionKind.Incoming;
            model.IncomingPage = page;
            Dispatcher.UIThread.RunJobs();
            Assert.True(page is AdminIncomingPage.Filter ? model.ShowsIncomingFilter : model.ShowsIncomingTransfer);

            var boxes = window.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible).ToArray();
            Assert.NotEmpty(boxes);
            Assert.All(boxes, box =>
                Assert.True(box.TranslatePoint(new Point(box.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width + 1));
            Snapshot.Save(window.CaptureRenderedFrame()!, "admin-" + page);
        }
        finally
        {
            model.Revert();
            window.Close();
        }

        Assert.True(errors.Errors.Count == 0, string.Join(Environment.NewLine, errors.Errors.Distinct()));
    }

    [AvaloniaFact]
    public void Спам_живёт_в_своей_вкладке_с_красным_крестиком()
    {
        using var home = new TemporaryHome();
        using var errors = new BindingErrors();
        using var store = new CallHistoryStore(new CallHistoryStore.Settings(Path.Combine(home.Path, "history.db")));
        var profile = Guid.NewGuid();
        var today = DateTimeOffset.Now.Date.AddHours(12);
        Add(store, profile, "3433568983", today.AddMinutes(1), CallOutcome.Filtered);
        Add(store, profile, "4996719746", today.AddMinutes(2), CallOutcome.Filtered);
        Add(store, profile, "9061993910", today.AddMinutes(5), CallOutcome.Missed);
        Add(store, profile, "9161234567", today.AddMinutes(6), CallOutcome.Completed);
        store.Flush();

        var model = new CallHistoryViewModel(store, profile, "701", false, () => 30);
        Assert.Contains(model.Filters, item => item.Filter == HistoryFilter.Spam);
        Assert.DoesNotContain(model.Rows.OfType<CallRecord>(), record => record.Outcome is CallOutcome.Filtered);

        var window = new CallHistoryWindow(model);
        window.Show();
        try
        {
            model.Filter = HistoryFilter.Spam;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, model.Rows.OfType<CallRecord>().Count());
            Assert.All(model.Rows.OfType<CallRecord>(), record => Assert.Equal(CallOutcome.Filtered, record.Outcome));

            var badges = window.GetVisualDescendants().OfType<OutcomeBadge>()
                .Where(badge => badge.IsEffectivelyVisible && badge.DataContext is CallRecord).ToArray();
            Assert.Equal(2, badges.Length);
            Assert.All(badges, badge =>
            {
                Assert.Equal(CallOutcome.Filtered, badge.Outcome);
                Assert.Contains("spam", badge.Classes);
            });
            Snapshot.Save(window.CaptureRenderedFrame()!, "history-spam");
        }
        finally
        {
            window.Close();
        }

        Assert.True(errors.Errors.Count == 0, string.Join(Environment.NewLine, errors.Errors.Distinct()));
    }

    private static void Add(CallHistoryStore store, Guid profile, string number, DateTimeOffset at, CallOutcome outcome)
    {
        var record = new CallRecord
        {
            CallId = Guid.NewGuid().ToString("N"),
            Direction = CallDirection.Incoming,
            Number = number,
            ProfileId = profile,
            StartedAt = at,
        };
        store.Begin(record);
        if (outcome is CallOutcome.Completed)
        {
            store.MarkAnswered(record.Id, at.AddSeconds(1));
        }

        store.Finish(record.Id, "test", outcome, at.AddSeconds(1));
    }
}
