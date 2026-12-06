using System;
using System.Linq;
using System.Runtime.InteropServices;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace vfaux;

internal enum WeeklyPuzzleTexture
{
    // Background textures
    Hidden = 5,
    Blank = 6,
    Blocked = 9,
}

internal enum WeeklyPuzzlePrizeTexture
{
    TinyBox = 0,
    TinySwords = 1,
    TinyChest = 2,
    TinyCommander = 3,
    BoxTL = 4,
    BoxTR = 5,
    BoxBL = 6,
    BoxBR = 7,
    ChestTL = 8,
    ChestTR = 9,
    ChestBL = 10,
    ChestBR = 11,
    SwordsTL = 12,
    SwordsTR = 13,
    SwordsML = 14,
    SwordsMR = 15,
    SwordsBL = 16,
    SwordsBR = 17,
    Commander = 18,
}

public sealed class Plugin : IDalamudPlugin
{
    public static IPluginLog? Log;

    public IDalamudPluginInterface DalamudPluginInterface { get; init; }
    public ICommandManager CommandManager { get; init; }
    public IAddonLifecycle AddonLifecycle { get; init; }
    public INotificationManager NotificationManager { get; init; }
    public IGameGui GameGui { get; init; }
    public IFramework Framework { get; init; }

    private BoardState _board = new();
    private Solver _solver = new();
    private readonly Configuration _config;
    private readonly Action _openConfigUi;

    private const int TileCount = BoardState.Width * BoardState.Height;

    // 遊戲建盤時第 k 格（列優先）的按鈕元件節點編號＝FirstTileNodeId + k。
    private const uint FirstTileNodeId = 52;

    // 每次開啟幻巧拼圖視窗（PostSetup）重設：同一次開窗裡每種異常最多記一行。
    private bool _loggedUnknownTile;
    private bool _loggedInconsistent;
    private bool _loggedBoardNotFound;

    // 盤面快取：讀到的 36 格與求解策略都和上次一樣就沿用上次的解，只重套顏色。
    private readonly BoardState.Tile[] _scratchTiles = new BoardState.Tile[TileCount];
    private BoardState.Tile[]? _lastTiles;
    private bool _lastFindSwordsFirst;
    private int[] _lastSolution = new int[TileCount];
    private int _lastBestScore = -1;
    private bool _boardRecognized;

    // 沒有提示（找不到盤面或認不得圖樣）要連續這麼久才通知，避開開窗頭幾幀還沒讀到盤面的情況。
    private const long NoHintNotifyDelayMs = 1000;
    private long _noHintSince = -1;
    private bool _notifiedNoHint;

    public WindowSystem WindowSystem = new("vfaux");
    private PluginWindow _wnd;

    public Plugin(IDalamudPluginInterface dalamud, ICommandManager commmandManager, IPluginLog log, INotificationManager notificationManager, IAddonLifecycle addonLifecycle, IGameGui gameGui, IFramework framework)
    {
        Log = log;

        // Must run before the window is constructed or the command registered, as those
        // resolve their .Loc() text once at construction time.
        Localization.Init(dalamud.AssemblyLocation.DirectoryName);

        DalamudPluginInterface = dalamud;
        CommandManager = commmandManager;
        NotificationManager = notificationManager;
        AddonLifecycle = addonLifecycle;
        GameGui = gameGui;
        Framework = framework;

        _config = dalamud.GetPluginConfig() as Configuration ?? new Configuration();
        _solver.FindSwordsFirst = _config.FindSwordsFirst;

        _wnd = new(_board, _solver, SaveSolverStrategy);
        WindowSystem.AddWindow(_wnd);
        CommandManager.AddHandler("/vfaux",
            new CommandInfo((_, _) => _wnd.IsOpen = true) { HelpMessage = "Show plugin window".Loc() });

        AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "WeeklyPuzzle", OnPuzzleSetup);
        AddonLifecycle.RegisterListener(AddonEvent.PreDraw, "WeeklyPuzzle", SyncWithGameState);
        DalamudPluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        _openConfigUi = () => _wnd.IsOpen = true;
        DalamudPluginInterface.UiBuilder.OpenConfigUi += _openConfigUi;
        DalamudPluginInterface.ActivePluginsChanged += OnActivePluginsChanged;

        if (DalamudPluginInterface.InstalledPlugins.Any((plugin) => plugin.InternalName == "FauxHollowsSolver" && plugin.IsLoaded))
            ShowEzFauxHollowsError();
    }

    public void Dispose()
    {
        DalamudPluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        AddonLifecycle.UnregisterListener(SyncWithGameState);
        AddonLifecycle.UnregisterListener(OnPuzzleSetup);
        CommandManager.RemoveHandler("/vfaux");
        DalamudPluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        DalamudPluginInterface.UiBuilder.OpenConfigUi -= _openConfigUi;
        WindowSystem.RemoveAllWindows();

        // 卸載時把染過的格子顏色歸零；只在框架執行緒、且不是遊戲關閉中才碰視窗節點。
        if (Framework.IsInFrameworkUpdateThread && !Framework.IsFrameworkUnloading)
            ClearAddonColors();
    }

    private void SaveSolverStrategy()
    {
        _config.FindSwordsFirst = _solver.FindSwordsFirst;
        DalamudPluginInterface.SavePluginConfig(_config);
    }

    private unsafe void ClearAddonColors()
    {
        var addon = GameGui.GetAddonByName("WeeklyPuzzle");
        if (addon.IsNull || !addon.IsReady)
            return;

        Span<nint> buttons = stackalloc nint[TileCount];
        if (FindTileButtons((AtkUnitBase*)addon.Address, buttons))
            UpdateAddonColors(buttons, new int[TileCount], -1);
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.AffectedInternalNames.Contains("FauxHollowsSolver") && args.Kind == PluginListInvalidationKind.Loaded)
            ShowEzFauxHollowsError();
    }

    private void ShowEzFauxHollowsError()
    {
        NotificationManager.AddNotification(new()
        {
            Title = "Easier Faux Hollows",
            Content = "Easier Faux Hollows is not compatible with ezFauxHollows".Loc(),
            Type = Dalamud.Interface.ImGuiNotification.NotificationType.Error
        });
    }

    private void OnPuzzleSetup(AddonEvent type, AddonArgs args)
    {
        _loggedUnknownTile = false;
        _loggedInconsistent = false;
        _loggedBoardNotFound = false;
        _lastTiles = null;
        _noHintSince = -1;
        _notifiedNoHint = false;
    }

    private unsafe void SyncWithGameState(AddonEvent type, AddonArgs args)
    {
        if (!args.Addon.IsVisible || !args.Addon.IsReady) return;

        Span<nint> buttons = stackalloc nint[TileCount];
        if (!FindTileButtons((AtkUnitBase*)args.Addon.Address, buttons))
        {
            if (!_loggedBoardNotFound)
            {
                _loggedBoardNotFound = true;
                Log?.Information("幻巧拼圖：找不到 36 格盤面按鈕或版面不符（可能是遊戲改版），這次開啟視窗不讀盤面、不上色。");
            }
            _lastTiles = null;
            TrackNoHint(true);
            return;
        }

        ReadTileStateFromAddon(buttons, _scratchTiles);
        if (_lastTiles == null || _lastFindSwordsFirst != _solver.FindSwordsFirst
            || !MemoryMarshal.Cast<BoardState.Tile, int>(_scratchTiles.AsSpan()).SequenceEqual(MemoryMarshal.Cast<BoardState.Tile, int>(_lastTiles.AsSpan())))
        {
            // BoardState 會留著傳進去的陣列，所以給它一份複本，暫存陣列下一幀照常重用。
            var tiles = (BoardState.Tile[])_scratchTiles.Clone();
            if (!_board.Update(tiles) && !_loggedInconsistent)
            {
                _loggedInconsistent = true;
                Log?.Error($"Inconsistent tile pattern: first inconsistent tile #{_board.InconsistentAt} = {tiles[_board.InconsistentAt]} (logged once per puzzle window)");
            }
            _lastSolution = _solver.Solve(_board);
            _lastBestScore = _lastSolution.Max();
            if (_lastBestScore == 0)
                _lastBestScore = -1;
            _boardRecognized = _solver.MatchingSheet(_board) != null;
            _lastTiles = tiles;
            _lastFindSwordsFirst = _solver.FindSwordsFirst;
        }

        TrackNoHint(!_boardRecognized);
        UpdateAddonColors(buttons, _lastSolution, _lastBestScore);
    }

    private void TrackNoHint(bool noHint)
    {
        if (!noHint)
        {
            _noHintSince = -1;
            return;
        }

        var now = Environment.TickCount64;
        if (_noHintSince < 0)
        {
            _noHintSince = now;
            return;
        }

        if (_notifiedNoHint || now - _noHintSince < NoHintNotifyDelayMs)
            return;

        _notifiedNoHint = true;
        NotificationManager.AddNotification(new()
        {
            Title = "Easier Faux Hollows",
            Content = "This board is not recognized, so no hints are shown".Loc(),
            Type = Dalamud.Interface.ImGuiNotification.NotificationType.Warning
        });
    }

    private unsafe void ReadTileStateFromAddon(ReadOnlySpan<nint> buttons, BoardState.Tile[] result)
    {
        var unknownCount = 0;
        var firstUnknown = -1;
        ushort firstBg = 0, firstIcon = 0;
        for (int tileIndex = 0; tileIndex < TileCount; ++tileIndex)
        {
            ref var tileState = ref result[tileIndex];

            var tileButton = (AtkComponentBase*)buttons[tileIndex];
            var tileBackgroundImage = GetBackgroundImageNode(tileButton);
            var tileIconImage = GetIconImageNode(tileButton);

            // 節點取不到就把這格當成未知（Tile.Unknown 是 0，AnalyzeBoard 不會誤判成任何棋型）。
            if (tileBackgroundImage == null || tileIconImage == null)
            {
                tileState = BoardState.Tile.Unknown;
                continue;
            }

            tileState = (WeeklyPuzzleTexture)tileBackgroundImage->PartId switch
            {
                WeeklyPuzzleTexture.Hidden => BoardState.Tile.Hidden,
                WeeklyPuzzleTexture.Blocked => BoardState.Tile.Blocked,
                WeeklyPuzzleTexture.Blank => !tileIconImage->IsVisible() ? BoardState.Tile.Empty : (WeeklyPuzzlePrizeTexture)tileIconImage->PartId switch
                {
                    WeeklyPuzzlePrizeTexture.BoxTL => BoardState.Tile.BoxTL,
                    WeeklyPuzzlePrizeTexture.BoxTR => BoardState.Tile.BoxTR,
                    WeeklyPuzzlePrizeTexture.BoxBL => BoardState.Tile.BoxBL,
                    WeeklyPuzzlePrizeTexture.BoxBR => BoardState.Tile.BoxBR,
                    WeeklyPuzzlePrizeTexture.ChestTL => BoardState.Tile.ChestTL,
                    WeeklyPuzzlePrizeTexture.ChestTR => BoardState.Tile.ChestTR,
                    WeeklyPuzzlePrizeTexture.ChestBL => BoardState.Tile.ChestBL,
                    WeeklyPuzzlePrizeTexture.ChestBR => BoardState.Tile.ChestBR,
                    WeeklyPuzzlePrizeTexture.SwordsTL => BoardState.Tile.SwordsTL,
                    WeeklyPuzzlePrizeTexture.SwordsTR => BoardState.Tile.SwordsTR,
                    WeeklyPuzzlePrizeTexture.SwordsML => BoardState.Tile.SwordsML,
                    WeeklyPuzzlePrizeTexture.SwordsMR => BoardState.Tile.SwordsMR,
                    WeeklyPuzzlePrizeTexture.SwordsBL => BoardState.Tile.SwordsBL,
                    WeeklyPuzzlePrizeTexture.SwordsBR => BoardState.Tile.SwordsBR,
                    WeeklyPuzzlePrizeTexture.Commander => BoardState.Tile.Commander,
                    _ => BoardState.Tile.Unknown
                },
                _ => BoardState.Tile.Unknown
            };

            if (tileState == BoardState.Tile.Unknown)
            {
                if (unknownCount++ == 0)
                {
                    firstUnknown = tileIndex;
                    firstBg = tileBackgroundImage->PartId;
                    firstIcon = tileIconImage->PartId;
                }
                continue;
            }

            // 旋轉只對雙劍／箱子／寶箱有意義（拿來算方向）；其他格的圖示旋轉不併進旗標，免得被當成別的種類。
            if (!BoardState.IsSwordsOrBoxChest(tileState))
                continue;

            var rotation = tileIconImage->AtkResNode.Rotation;
            if (rotation < 0)
                tileState |= BoardState.Tile.RotatedL;
            else if (rotation > 0)
                tileState |= BoardState.Tile.RotatedR;
        }

        if (unknownCount > 0 && !_loggedUnknownTile)
        {
            _loggedUnknownTile = true;
            Log?.Error($"Unexpected tile state at {firstUnknown % BoardState.Width}x{firstUnknown / BoardState.Width}: bg={firstBg}, icon={firstIcon} ({unknownCount} unknown tiles; logged once per puzzle window)");
        }
    }

    private unsafe void UpdateAddonColors(ReadOnlySpan<nint> buttons, int[] solution, int bestScore)
    {
        for (int tileIndex = 0; tileIndex < TileCount; ++tileIndex)
        {
            var soln = solution[tileIndex];
            var tileBackgroundImage = GetBackgroundImageNode((AtkComponentBase*)buttons[tileIndex]);

            // 取不到就跳過這格的上色（下面是對節點的寫入，null 進去等同寫位址 0 附近）。
            if (tileBackgroundImage == null)
                continue;

            var (r, g, b) = soln switch
            {
                Solver.ConfirmedSword => (31, 174, 186),
                Solver.ConfirmedBoxChest => (180, 173, 44),
                Solver.PotentialFox => (193, 98, 186),
                _ => soln == bestScore ? (32, 143, 46) : (0, 0, 0)
            };
            tileBackgroundImage->AddRed = (short)r;
            tileBackgroundImage->AddGreen = (short)g;
            tileBackgroundImage->AddBlue = (short)b;
        }
    }

    /// <summary>
    /// 36 格的按鈕元件，查法同遊戲 WeeklyPuzzle 建盤（GetComponentButtonById）：ULD 物件節點表裡節點編號
    /// FirstTileNodeId+k、元件型別是按鈕類。只讀 AtkUnitBase／節點／元件的基底欄位，不碰 AddonWeeklyPuzzle.GameBoard：
    /// 衍生欄位位移改版對不上時是非 null 壞指標，解參考＝攔不到的 AVE；這裡對不上只會回 false（整盤不讀不染）。
    /// </summary>
    private static unsafe bool FindTileButtons(AtkUnitBase* addon, Span<nint> buttons)
    {
        buttons.Clear();
        if (addon == null)
            return false;

        var uld = &addon->UldManager;
        if ((uld->ResourceFlags & AtkUldManagerResourceFlag.Initialized) == 0 || uld->Objects == null)
            return false;

        var objects = uld->Objects;
        if (objects->NodeList == null)
            return false;

        var found = 0;
        for (var i = 0; i < objects->NodeCount; i++)
        {
            var node = objects->NodeList[i];
            if (node == null)
                continue;

            var k = node->NodeId - FirstTileNodeId;
            if (k >= TileCount || buttons[(int)k] != 0)
                continue;

            var button = AsButtonComponent(node);
            if (button == null)
                return false;

            buttons[(int)k] = (nint)button;
            found++;
        }

        return found == TileCount;
    }

    // 同遊戲 GetComponentButtonById 的判斷：元件節點、元件 ULD 已初始化且是元件型、元件型別是按鈕類。
    private static unsafe AtkComponentBase* AsButtonComponent(AtkResNode* node)
    {
        if ((ushort)node->Type < 1000)
            return null;

        var component = ((AtkComponentNode*)node)->Component;
        if (component == null)
            return null;

        const AtkUldManagerResourceFlag ready = AtkUldManagerResourceFlag.Initialized | AtkUldManagerResourceFlag.ArraysAllocated;
        var uld = &component->UldManager;
        if ((uld->ResourceFlags & ready) != ready || uld->BaseType != AtkUldManagerBaseType.Component || uld->Objects == null)
            return null;

        return ((AtkUldComponentInfo*)uld->Objects)->ComponentType switch
        {
            ComponentType.Button or ComponentType.CheckBox or ComponentType.RadioButton
                or ComponentType.Tab or ComponentType.ListItemRenderer => component,
            _ => null,
        };
    }

    /// <summary>
    /// 取出按鈕元件底下寫死索引的影像節點。
    /// 按鈕本身、NodeList、以及索引處的元素三者都可能是空指標（版面重建期間常態），
    /// 而寫死的索引也不保證在 NodeListCount 之內、也不保證是影像節點；任何一項不成立就回 null 交給呼叫端判斷——
    /// 直接解參考下去是 AccessViolation，try/catch 攔不到。
    /// </summary>
    private static unsafe AtkImageNode* GetImageNode(AtkComponentBase* button, uint index)
    {
        if (button == null || button->UldManager.NodeList == null || button->UldManager.NodeListCount <= index)
            return null;

        var node = button->UldManager.NodeList[index];
        return node == null || node->Type != NodeType.Image ? null : (AtkImageNode*)node;
    }

    private static unsafe AtkImageNode* GetBackgroundImageNode(AtkComponentBase* button) => GetImageNode(button, 3);
    private static unsafe AtkImageNode* GetIconImageNode(AtkComponentBase* button) => GetImageNode(button, 6);
}
