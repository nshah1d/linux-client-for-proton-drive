using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Service;
using DriveLinux.App.Tray;
using DriveLinux.App.ViewModels;
using DriveLinux.App.Views;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// The tray over stand-ins for the bus, the desktop, the service and the icon's platform step: each menu item sends
/// its exact operation or desktop action, the tray is made only while a host answers, closing the window hides it
/// into the tray or exits the app, a host that leaves shows the window again, and the icon follows the app's one
/// status.
/// </summary>
public sealed class TrayTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>With a host the tray is made, and closing the window hides it: the app stays within reach in the tray.</summary>
    [AvaloniaFact]
    public async Task WithAHostTheTrayIsMadeAndClosingTheWindowHidesIt()
    {
        var wired = await WireAsync(Bus.Up(), One("up_to_date"));

        Assert.Single(wired.Icons.Shown);

        var closed = false;
        wired.Window.Closed += (_, _) => closed = true;
        wired.Window.Close();

        Assert.False(closed);
        Assert.False(wired.Window.IsVisible);
        Assert.Empty(wired.Icons.Removed);
    }

    /// <summary>Without a host no tray is made, and closing the window exits the app, because nothing else could reach it.</summary>
    [AvaloniaFact]
    public async Task WithoutAHostNoTrayIsMadeAndClosingTheWindowExits()
    {
        var wired = await WireAsync(new Bus(host: false), One("up_to_date"));

        Assert.Empty(wired.Icons.Shown);

        var closed = false;
        wired.Window.Closed += (_, _) => closed = true;
        wired.Window.Close();

        Assert.True(closed);
    }

    /// <summary>A host that leaves removes the tray and shows the window again, so a hidden app is never stranded.</summary>
    [AvaloniaFact]
    public async Task AHostThatLeavesRemovesTheTrayAndShowsTheWindowAgain()
    {
        var wired = await WireAsync(Bus.Up(), One("up_to_date"));
        wired.Window.Close();
        Assert.False(wired.Window.IsVisible);

        wired.Bus.HostLeaves();

        Assert.Single(wired.Icons.Removed);
        Assert.True(wired.Window.IsVisible);
        Assert.Equal(2, wired.Bus.Questions);
    }

    /// <summary>Each menu item sends exactly what it should: sign in the launcher's terminal sign-in, a folder its path, the web Proton's own address, the app its window, and exit the app alone.</summary>
    [AvaloniaFact]
    public async Task EachMenuItemSendsItsExactOperationOrDesktopAction()
    {
        var wired = await WireAsync(Bus.Up(), One("signed_out"));
        var icon = wired.Icons.Shown.Single();
        var menu = icon.Menu!;

        Assert.True(Item(menu, "Sign in").IsVisible);
        Item(menu, "Sign in").Command!.Execute(null);
        Assert.Equal(ServiceClient.InstalledLauncher, wired.Desktop.Terminal);
        Assert.Equal<IReadOnlyList<string>>(["sign-in", "--hold"], wired.Desktop.TerminalArguments!);

        Assert.True(Item(menu, "Open local folder").IsVisible);
        Item(menu, "Open local folder").Command!.Execute(null);
        Assert.Equal(["/home/user/Documents"], wired.Desktop.Opened);

        Item(menu, "Open Proton Drive in browser").Command!.Execute(null);
        Assert.Equal([TrayMenuViewModel.DriveWeb], wired.Desktop.Addresses);

        Item(menu, "Open Linux Client for Proton Drive").Command!.Execute(null);
        Assert.Contains("show", wired.Actions);

        Item(menu, TrayMenuViewModel.ExitLabel).Command!.Execute(null);
        Assert.Equal(["show", "exit"], wired.Actions);
    }

    /// <summary>With more than one root each root gets its own entry, named by its folder, and no single-folder entry is offered.</summary>
    [AvaloniaFact]
    public async Task EachRootGetsItsOwnFolderEntry()
    {
        var wired = await WireAsync(Bus.Up(), Two("up_to_date", "up_to_date"));
        var menu = wired.Icons.Shown.Single().Menu!;

        Assert.DoesNotContain(menu.Items.OfType<NativeMenuItem>(), item => item.Header == "Open local folder");
        Item(menu, "Documents").Command!.Execute(null);
        Item(menu, "Pictures").Command!.Execute(null);
        Assert.Equal(["/home/user/Documents", "/home/user/Pictures"], wired.Desktop.Opened);
    }

    /// <summary>The five pauses reach the one folder with their ends under keys, the indefinite one with no end, and pause is offered only while the folder runs.</summary>
    [AvaloniaFact]
    public async Task TheFivePausesReachEveryFolderWithTheirEnds()
    {
        var wired = await WireAsync(Bus.Up(), One("up_to_date"));
        var menu = wired.Icons.Shown.Single().Menu!;

        var pause = Item(menu, "Pause sync");
        Assert.True(pause.IsVisible);
        Assert.False(Item(menu, "Resume sync").IsVisible);
        Assert.False(Item(menu, "Sign in").IsVisible);

        var options = pause.Menu!.Items.OfType<NativeMenuItem>().ToList();
        Assert.Equal(PauseChoice.All.Select(choice => choice.Label), options.Select(option => option.Header));
        foreach (var option in options)
        {
            await ((IAsyncRelayCommand)option.Command!).ExecuteAsync(null);
        }

        var pauses = wired.Service.Sent.Where(sent => sent.Operation == "pause").ToList();
        Assert.Equal(5, pauses.Count);
        Assert.All(pauses, sent => Assert.Equal(1, sent.Arguments!["root_id"]!.GetValue<int>()));
        Assert.All(pauses, sent => Assert.NotNull(sent.Key));
        Assert.All(pauses.Take(4), sent => Assert.True(sent.Arguments!.ContainsKey("until")));
        Assert.False(pauses[4].Arguments!.ContainsKey("until"));
    }

    /// <summary>While every root is paused the resume is offered instead of the pauses, and it reaches every root.</summary>
    [AvaloniaFact]
    public async Task ResumeReachesEveryRootWhileEveryRootIsPaused()
    {
        var wired = await WireAsync(Bus.Up(), Two("paused", "paused"));
        var menu = wired.Icons.Shown.Single().Menu!;

        Assert.False(Item(menu, "Pause sync").IsVisible);
        var resume = Item(menu, "Resume sync");
        Assert.True(resume.IsVisible);

        await ((IAsyncRelayCommand)resume.Command!).ExecuteAsync(null);

        var resumes = wired.Service.Sent.Where(sent => sent.Operation == "resume").ToList();
        Assert.Equal([1, 2], resumes.Select(sent => sent.Arguments!["root_id"]!.GetValue<int>()));
        Assert.All(resumes, sent => Assert.Single(sent.Arguments!));
    }

    /// <summary>The icon's state is folded from the app's one status, so it never says what the sidebar does not.</summary>
    [AvaloniaTheory]
    [InlineData("up_to_date", TrayIconState.Synchronized)]
    [InlineData("pending", TrayIconState.Synchronizing)]
    [InlineData("paused", TrayIconState.Paused)]
    [InlineData("changes_refused", TrayIconState.Warning)]
    [InlineData("failed", TrayIconState.Error)]
    [InlineData("signed_out", TrayIconState.Inactive)]
    public async Task TheIconFollowsTheAppsOneStatus(string state, TrayIconState expected)
    {
        var wired = await WireAsync(Bus.Up(), One(state));
        var drawn = wired.Draws.Count;

        // The step between goes through a state the case's own state is not, so the status genuinely changes both ways.
        var between = state == "pending" ? "up_to_date" : "pending";
        wired.Service.Roots = One(between);
        await wired.Model.RefreshAsync(Cancel);

        Assert.Equal(drawn + 1, wired.Draws.Count);
        Assert.Equal(TrayIconStates.From(wired.Model.Status.Display), wired.Wiring.IconState);

        wired.Service.Roots = One(state);
        await wired.Model.RefreshAsync(Cancel);

        Assert.Equal(expected, wired.Wiring.IconState);
        Assert.Equal(expected, wired.Draws[^1]);
    }

    /// <summary>
    /// Every state draws the mark with its badge. A frame must render; where PDL_SHOTS names a directory, each icon is
    /// saved there for the visual pass.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(States))]
    public void EveryStateDrawsTheMark(TrayIconState state)
    {
        using var bitmap = TrayDrawing.Render(state);

        Assert.NotNull(bitmap);
        Assert.Equal(new PixelSize(64, 64), bitmap.PixelSize);
        Assert.NotNull(TrayDrawing.Draw(state));
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            bitmap.Save(Path.Combine(directory, $"tray-{state.ToString().ToLowerInvariant()}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
    }

    public static TheoryData<TrayIconState> States => [.. Enum.GetValues<TrayIconState>()];

    private static NativeMenuItem Item(NativeMenu menu, string header) => menu.Items.OfType<NativeMenuItem>().Single(item => item.Header == header);

    private static JsonObject Root(int id, string path, string state) => new()
    {
        ["root_id"] = id,
        ["path"] = path,
        ["state"] = state,
        ["failures"] = new JsonArray(),
    };

    /// <summary>One root, the Documents folder, in the given state.</summary>
    private static JsonArray One(string state) => [Root(1, "/home/user/Documents", state)];

    /// <summary>The Documents and the Pictures root, each in its given state.</summary>
    private static JsonArray Two(string first, string second) => [Root(1, "/home/user/Documents", first), Root(2, "/home/user/Pictures", second)];

    /// <summary>Wires the whole tray over stand-ins: the model refreshed once, the host started, the wiring attached to a shown window.</summary>
    private static async Task<Wired> WireAsync(Bus bus, JsonArray roots)
    {
        var service = new RecordingService(roots);
        var desktop = new RecordingDesktop();
        var model = new MainViewModel(service, desktop, TimeProvider.System, TimeZoneInfo.Utc);
        await model.RefreshAsync(Cancel);
        var actions = new List<string>();
        var draws = new List<TrayIconState>();
        var icons = new RecordingIcons();
        var host = new TrayHost(bus);
        var menu = new TrayMenuViewModel(model, desktop, () => actions.Add("show"), () => actions.Add("exit"));
        var wiring = new TrayWiring(model, host, menu, icons, Draw);
        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();
        wiring.Attach(window);
        await host.StartAsync(Cancel);
        return new Wired(model, wiring, bus, service, desktop, icons, window, actions, draws);

        WindowIcon? Draw(TrayIconState state)
        {
            draws.Add(state);
            return null;
        }
    }

    private sealed record Wired(
        MainViewModel Model,
        TrayWiring Wiring,
        Bus Bus,
        RecordingService Service,
        RecordingDesktop Desktop,
        RecordingIcons Icons,
        MainWindow Window,
        List<string> Actions,
        List<TrayIconState> Draws);

    /// <summary>The bus as the tray's tests need it: scripted answers, and announcements the test fires itself.</summary>
    private sealed class Bus(bool host) : ITrayBus
    {
        private Action? _changed;

        public bool HostRegistered { get; private set; } = host;

        public int Questions { get; private set; }

        public static Bus Up() => new(host: true);

        public Task<bool> IsHostRegisteredAsync(CancellationToken cancellationToken)
        {
            Questions++;
            return Task.FromResult(HostRegistered);
        }

        public Task<IDisposable?> WatchHostChangesAsync(Action changed, CancellationToken cancellationToken)
        {
            _changed = changed;
            return Task.FromResult<IDisposable?>(null);
        }

        public void HostLeaves()
        {
            HostRegistered = false;
            _changed?.Invoke();
        }
    }

    /// <summary>Answers status with the roots the test has set, the account and the empty activity reads, accepting every operation and recording it.</summary>
    private sealed class RecordingService(JsonArray roots) : IServiceClient
    {
        public JsonArray Roots { get; set; } = roots;

        public List<(string Operation, JsonObject? Arguments, string? Key)> Sent { get; } = [];

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            Sent.Add((operation, arguments?.DeepClone() as JsonObject, idempotencyKey));
            return Task.FromResult<ServiceAnswer?>(operation switch
            {
                "status" => new ServiceAnswer("completed", Roots.DeepClone(), null, null),
                "account" => new ServiceAnswer("completed", new JsonObject
                {
                    ["display_name"] = "Test Person",
                    ["address"] = "person@example.invalid",
                    ["used_bytes"] = 1L,
                    ["max_bytes"] = 2L,
                }, null, null),
                "activity" or "conflicts" or "recovery" => new ServiceAnswer("completed", new JsonArray(), null, null),
                _ => new ServiceAnswer("accepted", new JsonObject(), null, null),
            });
        }
    }

    /// <summary>Records the icons the wiring shows and removes, holding the tray icon the menu is read from.</summary>
    private sealed class RecordingIcons : ITrayIcons
    {
        public List<TrayIcon> Shown { get; } = [];

        public List<TrayIcon> Removed { get; } = [];

        public void Show(TrayIcon icon) => Shown.Add(icon);

        public void Remove(TrayIcon icon) => Removed.Add(icon);
    }
}
