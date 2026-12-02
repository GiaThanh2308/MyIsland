using MyIsland.Core;
using MyIsland.Modules;
using MyIsland.Shell.Onboarding;
using MyIsland.Shell.Settings;

// Welcome tour checks: the show/no-show decision, DisabledModules from the feature choices, and what a finished
// or skipped tour writes. No window, no network, no settings files.
var failures = 0;
var checks = 0;

// ---------- when it shows ----------

await Test("fresh install shows the tour", () =>
{
    Assert(FirstRun.Decide(settingsExist: false, onboardingDone: false, diagnostic: false) == TourStart.Show);
    return Task.CompletedTask;
});
await Test("existing settings without the flag mark it done silently", () =>
{
    Assert(FirstRun.Decide(settingsExist: true, onboardingDone: false, diagnostic: false) == TourStart.MarkDone);
    return Task.CompletedTask;
});
await Test("flag set: nothing", () =>
{
    Assert(FirstRun.Decide(settingsExist: true, onboardingDone: true, diagnostic: false) == TourStart.None);
    // A flag in a file is never ignored, and a missing file always wins over a stale in-memory value.
    Assert(FirstRun.Decide(settingsExist: false, onboardingDone: true, diagnostic: false) == TourStart.Show);
    return Task.CompletedTask;
});
await Test("diagnostic runs never show it", () =>
{
    foreach (var exists in new[] { false, true })
        foreach (var done in new[] { false, true })
            Assert(FirstRun.Decide(exists, done, diagnostic: true) == TourStart.None);
    return Task.CompletedTask;
});
await Test("on demand: features are read-only, first run: editable", () =>
{
    var gs = new GeneralSettings { DisabledModules = ["note"] };
    var onDemand = new TourChoices(TourMode.OnDemand, gs, Ids(), DefaultOff());
    Assert(!onDemand.FeaturesEditable);
    onDemand.SetOn("note", true);
    onDemand.SetOn("media", false);
    Assert(!onDemand.IsOn("note") && onDemand.IsOn("media"));
    onDemand.Apply(gs, TourEnd.Finished);
    Assert(gs.DisabledModules.SequenceEqual(["note"]));
    Assert(new TourChoices(TourMode.FirstRun, new GeneralSettings(), Ids(), DefaultOff()).FeaturesEditable);
    return Task.CompletedTask;
});
await Test("OnboardingDone is never in a setup code", () =>
{
    var general = SetupCode.ShellSections.Single(s => s.Id == "general");
    Assert(!general.Shared.Fields.Any(f => f.StartsWith(nameof(GeneralSettings.OnboardingDone), StringComparison.OrdinalIgnoreCase)));
    Assert(typeof(GeneralSettings).GetProperty(nameof(GeneralSettings.OnboardingDone)) is not null);
    return Task.CompletedTask;
});

// ---------- feature choices ----------

await Test("declared feature defaults apply; DisabledModules lists switched-off default-on modules in order", () =>
{
    var gs = new GeneralSettings();
    var c = new TourChoices(TourMode.FirstRun, gs, Ids(), DefaultOff());
    Assert(ModuleList.All.All(m => c.IsOn(m.Id) == m.DefaultEnabled));
    c.SetOn("weather", false);
    c.SetOn("agents", false);
    c.SetOn("clipboard", false);
    c.SetOn("clipboard", true);
    c.Apply(gs, TourEnd.Finished);
    var expected = Ids().Where(id => id is "weather" or "agents").ToList();
    Assert(gs.DisabledModules.SequenceEqual(expected), string.Join(",", gs.DisabledModules));
    return Task.CompletedTask;
});
await Test("untouched features keep their defaults, also when skipped", () =>
{
    var gs = new GeneralSettings();
    new TourChoices(TourMode.FirstRun, gs, Ids(), DefaultOff()).Apply(gs, TourEnd.Skipped);
    Assert(gs.DisabledModules.Count == 0);
    return Task.CompletedTask;
});
await Test("a skip keeps the features toggled so far", () =>
{
    var gs = new GeneralSettings();
    var c = new TourChoices(TourMode.FirstRun, gs, Ids(), DefaultOff());
    c.SetOn("weather", false);
    c.Apply(gs, TourEnd.Skipped);
    Assert(gs.DisabledModules.SequenceEqual(["weather"]));
    return Task.CompletedTask;
});
await Test("ids the tour does not offer stay in DisabledModules", () =>
{
    var list = TourChoices.DisabledModules(["a", "b", "c"], new HashSet<string>(["c", "a"], StringComparer.OrdinalIgnoreCase), ["future", "B", "notegithub"]);
    Assert(list.SequenceEqual(["future", "notegithub", "a", "c"]), string.Join(",", list));
    return Task.CompletedTask;
});
await Test("every module is in exactly one Features group", () =>
{
    var grouped = ModuleList.TourGroups.SelectMany(g => g.Ids).ToList();
    Assert(grouped.Count == grouped.Distinct().Count());
    Assert(Ids().OrderBy(x => x).SequenceEqual(grouped.OrderBy(x => x)), string.Join(",", Ids().Except(grouped)));
    Assert(ModuleList.All.All(m => m.Glyph.Length > 0));
    return Task.CompletedTask;
});

// ---------- finish and skip ----------

await Test("finish applies the switches as shown", () =>
{
    var gs = new GeneralSettings();
    var c = new TourChoices(TourMode.FirstRun, gs, Ids(), DefaultOff());
    Assert(c.StartWithWindows); // on by default in the tour
    c.SetStartWithWindows(false);
    c.Apply(gs, TourEnd.Finished);
    Assert(!gs.StartWithWindows && gs.OnboardingDone);
    return Task.CompletedTask;
});
await Test("skip on a first run: start at login unchanged", () =>
{
    var gs = new GeneralSettings();
    new TourChoices(TourMode.FirstRun, gs, Ids(), DefaultOff()).Apply(gs, TourEnd.Skipped);
    Assert(!gs.StartWithWindows && gs.OnboardingDone);
    return Task.CompletedTask;
});
await Test("skip keeps toggles the user already changed", () =>
{
    var gs = new GeneralSettings();
    var c = new TourChoices(TourMode.FirstRun, gs, Ids(), DefaultOff());
    c.SetStartWithWindows(true);
    c.Apply(gs, TourEnd.Skipped);
    Assert(gs.StartWithWindows);
    return Task.CompletedTask;
});
await Test("on demand: a skip changes nothing but the flag", () =>
{
    var gs = new GeneralSettings { StartWithWindows = true, OnboardingDone = true };
    new TourChoices(TourMode.OnDemand, gs, Ids(), DefaultOff()).Apply(gs, TourEnd.Skipped);
    Assert(gs.StartWithWindows && gs.OnboardingDone);
    return Task.CompletedTask;
});
await Test("on demand: the finish switches start at the current values", () =>
{
    var gs = new GeneralSettings { StartWithWindows = false };
    var c = new TourChoices(TourMode.OnDemand, gs, Ids(), DefaultOff());
    Assert(!c.StartWithWindows);
    c.Apply(gs, TourEnd.Finished);
    Assert(!gs.StartWithWindows);
    return Task.CompletedTask;
});

Console.WriteLine($"{checks - failures}/{checks} onboarding checks passed.");
return failures == 0 ? 0 : 1;

static List<string> Ids() => ModuleList.All.Select(m => m.Id).ToList();
static IEnumerable<string> DefaultOff() => ModuleList.All.Where(m => !m.DefaultEnabled).Select(m => m.Id);

async Task Test(string name, Func<Task> test)
{
    checks++;
    try { await test(); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex); }
}

static void Assert(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
{
    if (!condition) throw new Exception("Assertion failed: " + what);
}
