using EliteSIP.AdminAccess;
using EliteSIP.App.Admin;
using EliteSIP.App.Incoming;
using EliteSIP.App.Settings;

namespace EliteSIP.App.Tests;

public sealed class AdministrationRoutingTests
{
    [Fact]
    public void Фильтр_и_автоперевод_правятся_черновиком_и_сохраняются()
    {
        var settings = new AppSettings();
        var model = new AdministrationViewModel(settings, new AdminAccessState());

        model.FilterEnabled = true;
        model.AddBaseFilter();
        model.AddFilterRule();
        model.FilterRules[1].Value = "4996719746";
        model.FilterRules[1].ActionName = nameof(CallFilterAction.Silent);
        model.TransferEnabled = true;
        model.AddTransferRule();
        model.TransferRules[0].Value = "9061993910";
        model.TransferRules[0].Target = "712";

        Assert.Empty(settings.CallFilter.Rules);
        model.Save();

        Assert.True(settings.CallFilter.IsActiveFor(string.Empty));
        Assert.Equal([CallFilterAction.Reject, CallFilterAction.Silent], settings.CallFilter.ToRules().Select(rule => rule.Action));
        Assert.Equal("712", CallRules.TransferTarget(settings.AutoTransfer.ToRules(), "89061993910"));
        Assert.True(settings.AutoTransfer.IsEnabled);
    }

    [Fact]
    public void Правка_фильтра_из_Spark_на_месте_снимает_управление_до_новой_ревизии()
    {
        var settings = new AppSettings();
        settings.Panel.PresetID = "p-2";
        settings.CallFilter.ManagedPresets = ["p-1"];
        settings.CallFilter.Rules.Add(new CallRuleSetting { Match = CallRuleMatch.Category, Value = "Landline" });

        var untouched = new AdministrationViewModel(settings, new AdminAccessState());
        Assert.False(untouched.FilterEnabled);
        untouched.Save();
        Assert.True(settings.CallFilter.IsServerManaged);

        var edited = new AdministrationViewModel(settings, new AdminAccessState()) { FilterEnabled = true };
        edited.Save();
        Assert.False(settings.CallFilter.IsServerManaged);
        Assert.True(settings.CallFilter.IsActiveFor("p-2"));
    }
}
