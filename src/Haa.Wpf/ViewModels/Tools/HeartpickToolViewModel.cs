using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows.Media.Imaging;
using Haa.Core.Config;
using Haa.Core.Formation;
using Haa.Core.Tools.Heartpick;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;

namespace Haa.Wpf.ViewModels.Tools;

public enum HeartpickStage
{
    Home,
    SelectPool,
    Question,
    Board
}

public enum HeartpickPoolSetupMode
{
    Quick,
    Custom
}

public sealed record HeartpickFilterOption(string Key, string Label)
{
    public override string ToString() => Label;
}

public sealed record HeartpickHistoryOption(HeartpickHistoryFilter Value, string Label)
{
    public override string ToString() => Label;
}

public static class HeartpickPlaceholderHelper
{
    public static string DisplayLabel(string name)
        => name.Replace((char)183, ' ').Trim();

    public static string BuildBadgeText(HeartpickCharacterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return BuildBadgeText(entry.DisplayName, entry.Name, entry.StableId);
    }

    public static string BuildBadgeText(string? displayName, string? fallbackName = null, string? stableId = null)
    {
        var raw = FirstNonEmpty(displayName, fallbackName, stableId)?.Trim() ?? "";
        if (raw.Length == 0)
            return "??";

        // Strip parenthetical suffixes like "（火）" when computing concise initials.
        var clean = StripBracketedSuffix(raw);
        if (clean.Length == 0)
            clean = raw;

        if (ContainsCjk(clean))
        {
            var sb = new StringBuilder(2);
            foreach (var ch in clean)
            {
                if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch))
                    continue;
                sb.Append(ch);
                if (sb.Length == 2)
                    break;
            }
            if (sb.Length > 0)
                return sb.ToString();
        }

        var tokens = clean.Split([' ', '-', '_', '/', '\'', (char)183, '.', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 2)
        {
            var a = FirstAlphaNum(tokens[0]);
            var b = FirstAlphaNum(tokens[1]);
            if (a != '\0' && b != '\0')
                return string.Create(2, (a, b), static (span, pair) =>
                {
                    span[0] = char.ToUpperInvariant(pair.a);
                    span[1] = char.ToUpperInvariant(pair.b);
                });
        }

        var letters = new StringBuilder(2);
        foreach (var ch in clean)
        {
            if (char.IsLetterOrDigit(ch))
            {
                letters.Append(char.ToUpperInvariant(ch));
                if (letters.Length == 2)
                    break;
            }
        }

        return letters.Length > 0 ? letters.ToString() : "??";
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(candidates[i]))
                return candidates[i];
        }
        return null;
    }

    private static string StripBracketedSuffix(string value)
    {
        int idx = value.IndexOfAny(['（', '(']);
        return idx > 0 ? value[..idx].Trim() : value;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if ((ch >= 0x4E00 && ch <= 0x9FFF) ||
                (ch >= 0x3040 && ch <= 0x30FF) ||
                (ch >= 0x3400 && ch <= 0x4DBF))
            {
                return true;
            }
        }
        return false;
    }

    private static char FirstAlphaNum(string token)
    {
        foreach (var ch in token)
        {
            if (char.IsLetterOrDigit(ch))
                return ch;
        }
        return '\0';
    }
}

public sealed class HeartpickCharacterCardVm
{
    private readonly int _decodeWidth;
    private BitmapSource? _icon;
    private bool _iconLoaded;

    public string StableId { get; }
    public string DisplayName { get; }
    public string IconPath { get; }
    public bool HasLocalIcon => !string.IsNullOrWhiteSpace(IconPath);
    public string BadgeText { get; }

    public BitmapSource? Icon
    {
        get
        {
            if (!_iconLoaded)
            {
                _iconLoaded = true;
                _icon = HasLocalIcon ? BitmapHelper.LoadFrozenIcon(IconPath, _decodeWidth) : null;
            }
            return _icon;
        }
    }

    public HeartpickCharacterCardVm(
        string stableId,
        string displayName,
        string iconPath,
        string badgeText,
        int decodeWidth = 144)
    {
        StableId = stableId;
        DisplayName = HeartpickPlaceholderHelper.DisplayLabel(displayName);
        IconPath = iconPath ?? "";
        BadgeText = string.IsNullOrWhiteSpace(badgeText) ? "??" : badgeText;
        _decodeWidth = decodeWidth;
    }

    public static HeartpickCharacterCardVm FromEntry(HeartpickCharacterEntry entry, int decodeWidth)
        => new(entry.StableId, entry.DisplayName, entry.IconPath,
            HeartpickPlaceholderHelper.BuildBadgeText(entry), decodeWidth);
}

public sealed class HeartpickSelectableCharacterVm : ObservableObject
{
    private readonly Action<HeartpickSelectableCharacterVm, bool> _onSelectionChanged;
    private BitmapSource? _icon;
    private bool _iconLoaded;
    private bool _isSelected;

    public string StableId { get; }
    public string DisplayName { get; }
    public string IconPath { get; }
    public bool HasLocalIcon => !string.IsNullOrWhiteSpace(IconPath);
    public string BadgeText { get; }

    public BitmapSource? Icon
    {
        get
        {
            if (!_iconLoaded)
            {
                _iconLoaded = true;
                _icon = HasLocalIcon ? BitmapHelper.LoadFrozenIcon(IconPath, 72) : null;
            }
            return _icon;
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value))
                return;
            _onSelectionChanged(this, value);
        }
    }

    public HeartpickSelectableCharacterVm(
        HeartpickCharacterEntry entry,
        bool isSelected,
        Action<HeartpickSelectableCharacterVm, bool> onSelectionChanged)
    {
        StableId = entry.StableId;
        DisplayName = HeartpickPlaceholderHelper.DisplayLabel(entry.DisplayName);
        IconPath = entry.IconPath ?? "";
        BadgeText = HeartpickPlaceholderHelper.BuildBadgeText(entry);
        _isSelected = isSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    internal void SetSelectedSilent(bool value)
    {
        if (_isSelected == value)
            return;
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }
}

public sealed class HeartpickStandingRowVm
{
    private BitmapSource? _icon;
    private bool _iconLoaded;

    public int Rank { get; }
    public string RankText => $"#{Rank}";
    public bool IsTopThree => Rank <= 3;
    public string StableId { get; }
    public string DisplayName { get; }
    public double? Score { get; }
    public string ScoreText { get; }
    public HeartpickRankBand? Range { get; }
    public string RangeText { get; }
    public string IconPath { get; }
    public bool HasLocalIcon => !string.IsNullOrWhiteSpace(IconPath);
    public string BadgeText { get; }

    public BitmapSource? Icon
    {
        get
        {
            if (!_iconLoaded)
            {
                _iconLoaded = true;
                _icon = HasLocalIcon ? BitmapHelper.LoadFrozenIcon(IconPath, 64) : null;
            }
            return _icon;
        }
    }

    public HeartpickStandingRowVm(
        int rank,
        string stableId,
        string displayName,
        double? score,
        HeartpickRankBand? range,
        string iconPath,
        string badgeText)
    {
        Rank = rank;
        StableId = stableId;
        DisplayName = HeartpickPlaceholderHelper.DisplayLabel(displayName);
        Score = score;
        ScoreText = score.HasValue ? score.Value.ToString("F2", CultureInfo.InvariantCulture) : "—";
        Range = range;
        RangeText = range.HasValue ? range.Value.ToString() : "—";
        IconPath = iconPath ?? "";
        BadgeText = string.IsNullOrWhiteSpace(badgeText) ? "??" : badgeText;
    }
}

/// <summary>
/// Built-in Toolbox Tool ("heartpick"):
/// Standalone offline character preference ranking &amp; standings export tool.
/// Strictly isolated via <see cref="ToolHostContext"/>.
/// </summary>
public sealed class HeartpickToolViewModel : ObservableObject, IToolboxTool
{
    public const string BuiltInToolId = HeartpickFormat.ToolId;

    private static readonly IReadOnlyList<HeartpickHistoryOption> BuiltInHistoryOptions =
    [
        new(HeartpickHistoryFilter.Any, "上局：不限"),
        new(HeartpickHistoryFilter.Top5, "上局：前五"),
        new(HeartpickHistoryFilter.Top10, "上局：前十"),
        new(HeartpickHistoryFilter.Ranked, "上局：已上榜"),
        new(HeartpickHistoryFilter.Unseen, "上局：未出场")
    ];

    private readonly ICharacterCatalogService _characterCatalog;
    private readonly IToolStateStore _toolStateStore;
    private readonly IDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly string _appRoot;
    private readonly HashSet<string> _selectedCustomIds = new(StringComparer.Ordinal);

    private HeartpickCatalog? _catalog;
    private HeartpickToolState _persistedState = new();
    private HeartpickRoundRecord? _activeRound;
    private IReadOnlyList<IReadOnlyList<string>>? _activeSchedule;
    private IReadOnlyList<string> _currentQuestionIds = [];
    private HeartpickInferenceModel? _currentQuestionModel;
    private HeartpickRoundRecord? _boardRound;
    private IReadOnlyList<HeartpickStandingRow> _boardStandings = [];

    private HeartpickStage _currentStage = HeartpickStage.Home;
    private HeartpickPoolSetupMode _poolSetupMode = HeartpickPoolSetupMode.Quick;

    private bool _isCatalogLoaded;
    private bool _isStateLoaded;
    private bool _catalogDirty;
    private bool _suppressCustomFilterRefresh;
    private int _disposed;

    // Quick setup stars (default 3–5 stars selected)
    private bool _quickStar5 = true;
    private bool _quickStar4 = true;
    private bool _quickStar3 = true;
    private bool _quickStar2;
    private bool _quickStar1;
    private int _quickPreviewCount;

    // Custom setup filters
    private bool _customStar5;
    private bool _customStar4;
    private bool _customStar3;
    private bool _customStar2;
    private bool _customStar1;
    private HeartpickFilterOption? _selectedGuild;
    private HeartpickFilterOption? _selectedSchool;
    private HeartpickFilterOption? _selectedElement;
    private HeartpickFilterOption? _selectedWeapon;
    private HeartpickHistoryOption _selectedHistoryOption = BuiltInHistoryOptions[0];
    private string _searchQuery = "";

    // Status
    private string _catalogWarning = "";
    private string _statusNotice = "";

    public string ToolId => BuiltInToolId;

    public ObservableCollection<HeartpickCharacterCardVm> ShowcaseItems { get; } = [];
    public ObservableCollection<HeartpickFilterOption> GuildOptions { get; } = [];
    public ObservableCollection<HeartpickFilterOption> SchoolOptions { get; } = [];
    public ObservableCollection<HeartpickFilterOption> ElementOptions { get; } = [];
    public ObservableCollection<HeartpickFilterOption> WeaponOptions { get; } = [];
    public IReadOnlyList<HeartpickHistoryOption> HistoryOptions => BuiltInHistoryOptions;
    public ObservableCollection<HeartpickSelectableCharacterVm> FilteredCustomItems { get; } = [];
    public ObservableCollection<HeartpickCharacterCardVm> CurrentQuestionCards { get; } = [];
    public ObservableCollection<HeartpickStandingRowVm> BoardRows { get; } = [];

    public HeartpickToolViewModel(ToolHostContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _characterCatalog = context.CharacterCatalog;
        _toolStateStore = context.ToolStateStore;
        _dialogs = context.Dialogs;
        _dispatcher = context.Dispatcher;
        _appRoot = context.AppRoot;

        _characterCatalog.CatalogInvalidated += OnCatalogInvalidated;

        // Home commands
        OpenQuickSetupCommand = new RelayCommand(OpenQuickSetup);
        StartFullTestCommand = new RelayCommand(() => StartFullTest(), () => NamedCharacterCount >= 2);
        OpenCustomSetupCommand = new RelayCommand(OpenCustomSetup);
        ResumeDraftCommand = new RelayCommand(ResumeDraft, () => HasDraft);
        ViewLastBoardCommand = new RelayCommand(ViewLastBoard, () => HasLastResult);

        // SelectPool commands
        BackToHomeCommand = new RelayCommand(ReturnToHome);
        StartQuickTestCommand = new RelayCommand(() => StartQuickTest(), () => CanStartQuickTest);
        StartCustomTestCommand = new RelayCommand(() => StartCustomTest(), () => CanStartCustomTest);
        SelectAllFilteredCommand = new RelayCommand(SelectAllFiltered, () => FilteredCustomItems.Count > 0);
        InvertFilteredSelectionCommand = new RelayCommand(InvertFilteredSelection, () => FilteredCustomItems.Count > 0);
        ClearCustomSelectionCommand = new RelayCommand(ClearCustomSelection, () => _selectedCustomIds.Count > 0);
        ResetCustomFiltersCommand = new RelayCommand(ResetCustomFilters);

        // Question commands
        PickCardCommand = new RelayCommand<HeartpickCharacterCardVm>(card =>
        {
            if (card is not null)
                PickCandidate(card.StableId);
        });
        LikeAllCommand = new RelayCommand(() => ApplyTieAnswer(HeartpickFeeling.Like), () => HasActiveQuestion);
        TieAllCommand = new RelayCommand(() => ApplyTieAnswer(null), () => HasActiveQuestion);
        IndifferentAllCommand = new RelayCommand(() => ApplyTieAnswer(HeartpickFeeling.Indifferent), () => HasActiveQuestion);
        SkipQuestionCommand = new RelayCommand(SkipQuestion, () => HasActiveQuestion);
        UndoCommand = new RelayCommand(UndoLastAnswer, () => CanUndo);
        FinishEarlyCommand = new RelayCommand(FinishEarly, () => CanFinishEarly);
        SaveAndReturnHomeCommand = new RelayCommand(SaveAndReturnHome);

        // Board commands
        StartRefineCommand = new RelayCommand(StartRefine, () => CanRefine);
        ExportBoardImageCommand = new AsyncRelayCommand(ExportBoardImageAsync, () => CanExportBoard);
    }

    // ---- Commands ----
    public RelayCommand OpenQuickSetupCommand { get; }
    public RelayCommand StartFullTestCommand { get; }
    public RelayCommand OpenCustomSetupCommand { get; }
    public RelayCommand ResumeDraftCommand { get; }
    public RelayCommand ViewLastBoardCommand { get; }

    public RelayCommand BackToHomeCommand { get; }
    public RelayCommand StartQuickTestCommand { get; }
    public RelayCommand StartCustomTestCommand { get; }
    public RelayCommand SelectAllFilteredCommand { get; }
    public RelayCommand InvertFilteredSelectionCommand { get; }
    public RelayCommand ClearCustomSelectionCommand { get; }
    public RelayCommand ResetCustomFiltersCommand { get; }

    public RelayCommand<HeartpickCharacterCardVm> PickCardCommand { get; }
    public RelayCommand LikeAllCommand { get; }
    public RelayCommand TieAllCommand { get; }
    public RelayCommand IndifferentAllCommand { get; }
    public RelayCommand SkipQuestionCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand FinishEarlyCommand { get; }
    public RelayCommand SaveAndReturnHomeCommand { get; }

    public RelayCommand StartRefineCommand { get; }
    public AsyncRelayCommand ExportBoardImageCommand { get; }

    // ---- Stage & Catalog Properties ----
    public HeartpickStage CurrentStage
    {
        get => _currentStage;
        private set
        {
            if (!SetProperty(ref _currentStage, value))
                return;
            OnPropertyChanged(nameof(IsHomeStage));
            OnPropertyChanged(nameof(IsSelectPoolStage));
            OnPropertyChanged(nameof(IsQuestionStage));
            OnPropertyChanged(nameof(IsBoardStage));
            NotifyBoardCommands();
        }
    }

    public bool IsHomeStage => CurrentStage == HeartpickStage.Home;
    public bool IsSelectPoolStage => CurrentStage == HeartpickStage.SelectPool;
    public bool IsQuestionStage => CurrentStage == HeartpickStage.Question;
    public bool IsBoardStage => CurrentStage == HeartpickStage.Board;

    public HeartpickPoolSetupMode PoolSetupMode
    {
        get => _poolSetupMode;
        private set
        {
            if (!SetProperty(ref _poolSetupMode, value))
                return;
            OnPropertyChanged(nameof(IsQuickSetup));
            OnPropertyChanged(nameof(IsCustomSetup));
            OnPropertyChanged(nameof(SelectPoolTitle));
        }
    }

    public bool IsQuickSetup => PoolSetupMode == HeartpickPoolSetupMode.Quick;
    public bool IsCustomSetup => PoolSetupMode == HeartpickPoolSetupMode.Custom;
    public string SelectPoolTitle => IsQuickSetup ? "快速测试 - 星级筛选" : "自定义测试 - 筛选角色池";

    public bool IsCatalogLoaded => _isCatalogLoaded;
    public bool NeedsCatalogReload => _catalogDirty;
    public HeartpickCatalog? Catalog => _catalog;

    public int TotalCatalogCount => _catalog?.Entries.Count ?? 0;
    public int NamedCharacterCount => _catalog?.NamedEntries.Count ?? 0;
    public int LocalIconCoveredCount => _catalog?.Entries.Count(static e => e.HasLocalIcon) ?? 0;
    public int PlaceholderOnlyCount => _catalog?.Entries.Count(static e => !e.HasLocalIcon) ?? 0;

    public string CatalogWarning
    {
        get => _catalogWarning;
        private set => SetProperty(ref _catalogWarning, value);
    }

    public string StatusNotice
    {
        get => _statusNotice;
        private set => SetProperty(ref _statusNotice, value);
    }

    // ---- Home Draft / Last Result Summary ----
    public bool HasDraft => _persistedState.Draft is { Finished: false };
    public bool HasLastResult => _persistedState.Result is not null;

    public string DraftSummaryText
    {
        get
        {
            var draft = _persistedState.Draft;
            if (draft is null || draft.Finished)
                return "";
            int done = Math.Max(0, draft.Log.Count - draft.Start);
            int total = Math.Max(1, draft.End - draft.Start);
            return $"{FormatRoundType(draft.Type)}，已完成 {done}/{total} 题";
        }
    }

    public string LastResultSummaryText
    {
        get
        {
            if (_persistedState.Result is { } res)
            {
                var topRows = HeartpickEngine.Standings(res, _catalog);
                string top1 = topRows.Count > 0 ? topRows[0].DisplayName : "无";
                return $"{FormatRoundType(res.Type)} - 上榜 {topRows.Count} 位 - Top 1：{top1}";
            }
            return "";
        }
    }

    // ---- Quick Setup Properties ----
    public bool QuickStar5
    {
        get => _quickStar5;
        set { if (SetProperty(ref _quickStar5, value)) UpdateQuickPoolPreview(); }
    }

    public bool QuickStar4
    {
        get => _quickStar4;
        set { if (SetProperty(ref _quickStar4, value)) UpdateQuickPoolPreview(); }
    }

    public bool QuickStar3
    {
        get => _quickStar3;
        set { if (SetProperty(ref _quickStar3, value)) UpdateQuickPoolPreview(); }
    }

    public bool QuickStar2
    {
        get => _quickStar2;
        set { if (SetProperty(ref _quickStar2, value)) UpdateQuickPoolPreview(); }
    }

    public bool QuickStar1
    {
        get => _quickStar1;
        set { if (SetProperty(ref _quickStar1, value)) UpdateQuickPoolPreview(); }
    }

    public int QuickPreviewCount
    {
        get => _quickPreviewCount;
        private set
        {
            if (!SetProperty(ref _quickPreviewCount, value))
                return;
            OnPropertyChanged(nameof(QuickPoolPreviewText));
            OnPropertyChanged(nameof(CanStartQuickTest));
            StartQuickTestCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanStartQuickTest => QuickPreviewCount >= 2;

    public string QuickPoolPreviewText => QuickPreviewCount >= 2
        ? $"抽取 {QuickPreviewCount} 位角色，约 {EstimateRoundSteps(QuickPreviewCount, HeartpickRoundType.Quick)} 题"
        : "请至少勾选 1 个星级且候选角色不少于 2 位";

    // ---- Custom Setup Properties ----
    public bool CustomStar5
    {
        get => _customStar5;
        set { if (SetProperty(ref _customStar5, value)) RefreshCustomFilterIfNeeded(); }
    }

    public bool CustomStar4
    {
        get => _customStar4;
        set { if (SetProperty(ref _customStar4, value)) RefreshCustomFilterIfNeeded(); }
    }

    public bool CustomStar3
    {
        get => _customStar3;
        set { if (SetProperty(ref _customStar3, value)) RefreshCustomFilterIfNeeded(); }
    }

    public bool CustomStar2
    {
        get => _customStar2;
        set { if (SetProperty(ref _customStar2, value)) RefreshCustomFilterIfNeeded(); }
    }

    public bool CustomStar1
    {
        get => _customStar1;
        set { if (SetProperty(ref _customStar1, value)) RefreshCustomFilterIfNeeded(); }
    }

    public HeartpickFilterOption? SelectedGuild
    {
        get => _selectedGuild;
        set { if (SetProperty(ref _selectedGuild, value)) RefreshCustomFilterIfNeeded(); }
    }

    public HeartpickFilterOption? SelectedSchool
    {
        get => _selectedSchool;
        set { if (SetProperty(ref _selectedSchool, value)) RefreshCustomFilterIfNeeded(); }
    }

    public HeartpickFilterOption? SelectedElement
    {
        get => _selectedElement;
        set { if (SetProperty(ref _selectedElement, value)) RefreshCustomFilterIfNeeded(); }
    }

    public HeartpickFilterOption? SelectedWeapon
    {
        get => _selectedWeapon;
        set { if (SetProperty(ref _selectedWeapon, value)) RefreshCustomFilterIfNeeded(); }
    }

    public HeartpickHistoryOption SelectedHistoryOption
    {
        get => _selectedHistoryOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedHistoryOption, value))
                RefreshCustomFilterIfNeeded();
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            var next = value ?? "";
            if (SetProperty(ref _searchQuery, next))
                RefreshCustomFilterIfNeeded();
        }
    }

    public int FilteredCustomCount => FilteredCustomItems.Count;
    public int SelectedCustomCount => _selectedCustomIds.Count;
    public bool CanStartCustomTest => _selectedCustomIds.Count >= 2;
    public string CustomSelectionSummary => $"筛选结果 {FilteredCustomCount} 项 / 已选 {SelectedCustomCount} 位";

    // ---- Question Stage Properties ----
    public bool HasActiveQuestion => _activeRound is not null && CurrentQuestionCards.Count >= 2;
    public HeartpickRoundRecord? ActiveRound => _activeRound;
    public int ActivePoolCount => _activeRound?.Pool.Count ?? 0;
    public int AnsweredCount => _activeRound?.Log.Count ?? 0;
    public int RatedCount => _activeRound?.Log.Count(static e => e.Kind != HeartpickLogKind.Skip) ?? 0;

    public string RoundTitle => _activeRound is null ? "" : FormatRoundType(_activeRound.Type);

    public string QuestionProgressText
    {
        get
        {
            if (_activeRound is null)
                return "";
            int current = Math.Max(1, _activeRound.Log.Count - _activeRound.Start + 1);
            int total = Math.Max(1, _activeRound.End - _activeRound.Start);
            if (current > total)
                return $"第 {current} 题（至少评价 1 题后可结榜）";
            return $"第 {current}/{total} 题";
        }
    }

    public double QuestionProgressPercent
    {
        get
        {
            if (_activeRound is null)
                return 0.0;
            int done = Math.Max(0, _activeRound.Log.Count - _activeRound.Start);
            int total = Math.Max(1, _activeRound.End - _activeRound.Start);
            return Math.Clamp(done * 100.0 / total, 0.0, 100.0);
        }
    }

    public bool CanUndo => _activeRound is not null && _activeRound.Log.Count > _activeRound.Start;
    public bool CanFinishEarly => _activeRound is not null && _activeRound.Log.Any(static e => e.Kind != HeartpickLogKind.Skip);

    // ---- Board Stage Properties ----
    public HeartpickRoundRecord? BoardRound => _boardRound;

    public bool CanRefine => IsBoardStage && _boardRound is not null && BoardRows.Count >= 2;
    public bool CanExportBoard => IsBoardStage && _boardRound is not null && BoardRows.Count > 0;

    public string BoardTitle => $"心动角色榜单（共 {BoardRows.Count} 位）";

    // ---- Lifecycle (IToolboxTool) ----
    public void OnActivated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (!_isCatalogLoaded || _catalogDirty)
            EnsureCatalogLoaded(forceReload: _catalogDirty);
        if (!_isStateLoaded)
            LoadPersistedState();
    }

    public void OnDeactivated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_isStateLoaded && _activeRound is { Finished: false })
            SaveDraftQuietly(_activeRound);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _characterCatalog.CatalogInvalidated -= OnCatalogInvalidated;
    }

    // ---- Public Operations (also invoked by Commands & headless tests) ----
    public void EnsureCatalogLoaded(bool forceReload = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (_isCatalogLoaded && !forceReload && !_catalogDirty)
            return;

        FormationCatalog? formation = null;
        try
        {
            formation = _characterCatalog.GetCatalog();
        }
        catch
        {
            // Fallback gracefully when formation assets are missing.
        }

        _catalog = HeartpickCatalog.Load(Path.Combine(_appRoot, "assets"), formation);
        _isCatalogLoaded = true;
        _catalogDirty = false;

        ApplyLoadedCatalog();
    }

    public void OpenQuickSetup()
    {
        EnsureReady();
        StatusNotice = "";
        PoolSetupMode = HeartpickPoolSetupMode.Quick;
        CurrentStage = HeartpickStage.SelectPool;
        UpdateQuickPoolPreview();
    }

    public void OpenCustomSetup()
    {
        EnsureReady();
        StatusNotice = "";
        PoolSetupMode = HeartpickPoolSetupMode.Custom;
        CurrentStage = HeartpickStage.SelectPool;
        RefreshCustomFilter();
    }

    public void StartFullTest(int? seed = null)
    {
        EnsureReady();
        if (_catalog is null || _catalog.NamedEntries.Count < 2)
        {
            StatusNotice = "命名角色不足 2 位，无法启动完整测试。";
            return;
        }

        var pool = _catalog.NamedEntries.Select(static e => e.StableId).ToList();
        StartNewRound(HeartpickRoundType.Full, pool, seed ?? HeartpickEngine.CreateRandomSeed());
    }

    public void StartQuickTest(int? seed = null)
    {
        EnsureReady();
        if (_catalog is null)
            return;

        var stars = GetSelectedQuickStars();
        if (stars.Count == 0)
        {
            StatusNotice = "请至少选择一个星级。";
            return;
        }

        int effectiveSeed = seed ?? HeartpickEngine.CreateRandomSeed();
        var pool = _catalog.BuildQuickPool(stars, effectiveSeed, _persistedState.Result);
        if (pool.Count < 2)
        {
            StatusNotice = "当前所选星级的角色不足 2 位，无法开始测试。";
            return;
        }

        StartNewRound(HeartpickRoundType.Quick, pool, effectiveSeed);
    }

    public void StartCustomTest(int? seed = null)
    {
        EnsureReady();
        if (_catalog is null || _selectedCustomIds.Count < 2)
        {
            StatusNotice = "请至少选择 2 位角色。";
            return;
        }

        var orderedPool = new List<string>(_selectedCustomIds.Count);
        foreach (var entry in _catalog.Entries)
        {
            if (_selectedCustomIds.Contains(entry.StableId))
                orderedPool.Add(entry.StableId);
        }

        if (orderedPool.Count < 2)
        {
            StatusNotice = "已选角色不足 2 位，无法开始自定义测试。";
            return;
        }

        StartNewRound(HeartpickRoundType.Custom, orderedPool, seed ?? HeartpickEngine.CreateRandomSeed());
    }

    public void ResumeDraft()
    {
        EnsureReady();
        var draft = _persistedState.Draft;
        if (draft is null || draft.Finished)
        {
            StatusNotice = "当前没有可继续的未完成草稿。";
            return;
        }

        StatusNotice = "";
        ActivateRound(draft.Clone(), persistImmediately: false);
    }

    public void ViewLastBoard()
    {
        EnsureReady();
        StatusNotice = "";
        if (_persistedState.Result is { } res)
        {
            ShowBoard(res.Clone());
            return;
        }
        StatusNotice = "暂无可查看的历史榜单。";
    }

    public void PickCandidate(string stableId)
    {
        if (_activeRound is null || _currentQuestionIds.Count == 0 || string.IsNullOrWhiteSpace(stableId))
            return;
        if (!_currentQuestionIds.Contains(stableId, StringComparer.Ordinal))
            return;

        var next = HeartpickEngine.ApplyAnswer(
            _activeRound,
            _currentQuestionIds,
            HeartpickLogKind.Best,
            bestId: stableId,
            precomputedModel: _currentQuestionModel);
        CommitRoundStep(next);
    }

    public void ApplyTieAnswer(HeartpickFeeling? feeling)
    {
        if (_activeRound is null || _currentQuestionIds.Count == 0)
            return;

        var next = HeartpickEngine.ApplyAnswer(
            _activeRound,
            _currentQuestionIds,
            HeartpickLogKind.Tie,
            feeling: feeling,
            precomputedModel: _currentQuestionModel);
        CommitRoundStep(next);
    }

    public void SkipQuestion()
    {
        if (_activeRound is null || _currentQuestionIds.Count == 0)
            return;

        var next = HeartpickEngine.ApplyAnswer(
            _activeRound,
            _currentQuestionIds,
            HeartpickLogKind.Skip,
            precomputedModel: _currentQuestionModel);
        CommitRoundStep(next);
    }

    public void UndoLastAnswer()
    {
        if (!CanUndo || _activeRound is null)
            return;

        var undone = HeartpickEngine.UndoLastAnswer(_activeRound);
        undone.SavedAtUtc = DateTimeOffset.UtcNow;
        ActivateRound(undone, persistImmediately: true);
    }

    public void FinishEarly()
    {
        if (!CanFinishEarly || _activeRound is null)
            return;

        var finished = HeartpickEngine.FinishEarly(_activeRound);
        finished.SavedAtUtc = DateTimeOffset.UtcNow;
        if (finished.Finished)
            CompleteActiveRound(finished);
    }

    public void SaveAndReturnHome()
    {
        if (_activeRound is { Finished: false })
            SaveDraftQuietly(_activeRound);
        ReturnToHome();
    }

    public void ReturnToHome()
    {
        StatusNotice = "";
        CurrentStage = HeartpickStage.Home;
        SyncPersistedSummaryProperties();
    }

    public void StartRefine()
    {
        EnsureReady();
        if (!CanRefine || _boardRound is null)
            return;

        StatusNotice = "";
        var refineDraft = HeartpickEngine.CreateRefineRound(_boardRound, _catalog, _boardStandings);
        refineDraft.SavedAtUtc = DateTimeOffset.UtcNow;
        ActivateRound(refineDraft, persistImmediately: true);
    }

    public void SelectAllFiltered()
    {
        foreach (var item in FilteredCustomItems)
        {
            _selectedCustomIds.Add(item.StableId);
            item.SetSelectedSilent(true);
        }
        NotifyCustomSelectionChanged();
    }

    public void InvertFilteredSelection()
    {
        foreach (var item in FilteredCustomItems)
        {
            if (_selectedCustomIds.Contains(item.StableId))
            {
                _selectedCustomIds.Remove(item.StableId);
                item.SetSelectedSilent(false);
            }
            else
            {
                _selectedCustomIds.Add(item.StableId);
                item.SetSelectedSilent(true);
            }
        }
        NotifyCustomSelectionChanged();
    }

    public void ClearCustomSelection()
    {
        _selectedCustomIds.Clear();
        foreach (var item in FilteredCustomItems)
            item.SetSelectedSilent(false);
        NotifyCustomSelectionChanged();
    }

    public void ResetCustomFilters()
    {
        _suppressCustomFilterRefresh = true;
        try
        {
            CustomStar5 = false;
            CustomStar4 = false;
            CustomStar3 = false;
            CustomStar2 = false;
            CustomStar1 = false;
            SelectedGuild = GuildOptions.Count > 0 ? GuildOptions[0] : null;
            SelectedSchool = SchoolOptions.Count > 0 ? SchoolOptions[0] : null;
            SelectedElement = ElementOptions.Count > 0 ? ElementOptions[0] : null;
            SelectedWeapon = WeaponOptions.Count > 0 ? WeaponOptions[0] : null;
            SelectedHistoryOption = BuiltInHistoryOptions[0];
            SearchQuery = "";
        }
        finally
        {
            _suppressCustomFilterRefresh = false;
        }
        RefreshCustomFilter();
    }

    public async Task ExportBoardImageAsync()
    {
        if (!CanExportBoard)
            return;

        try
        {
            var path = _dialogs.SaveFile("导出心动角色榜单", "PNG 图片 (*.png)|*.png", "heartpick-ranking.png");
            if (string.IsNullOrWhiteSpace(path))
                return;

            var rows = new List<HeartpickBoardImageRow>(BoardRows.Count);
            foreach (var row in BoardRows)
                rows.Add(new HeartpickBoardImageRow(row.Rank, row.DisplayName, row.ScoreText, row.RangeText, row.BadgeText, row.Icon));

            var bytes = await HeartpickBoardImageRenderer.RenderPngAsync(BoardTitle, rows).ConfigureAwait(true);
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(true);
            _dialogs.ShowToast("心动角色榜单", "榜单图片已导出", systemNotify: false);
        }
        catch (Exception ex)
        {
            _dialogs.Alert("导出失败", $"写入图片失败：{ex.Message}", isError: true);
        }
    }

    // ---- Internal Helpers ----
    private void OnCatalogInvalidated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _catalogDirty = true;
        if (_dispatcher.CheckAccess())
            OnPropertyChanged(nameof(NeedsCatalogReload));
        else
            _dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(NeedsCatalogReload)));
    }

    private void EnsureReady()
    {
        if (!_isCatalogLoaded || _catalogDirty)
            EnsureCatalogLoaded(forceReload: _catalogDirty);
        if (!_isStateLoaded)
            LoadPersistedState();
    }

    private void ApplyLoadedCatalog()
    {
        if (_catalog is null)
            return;

        CatalogWarning = _catalog.IsDegraded
            ? "角色目录不可用，已切换到内置角色。"
            : "";

        RebuildShowcase();
        RebuildFilterDropdowns();
        UpdateQuickPoolPreview();

        OnPropertyChanged(nameof(IsCatalogLoaded));
        OnPropertyChanged(nameof(NeedsCatalogReload));
        OnPropertyChanged(nameof(TotalCatalogCount));
        OnPropertyChanged(nameof(NamedCharacterCount));
        OnPropertyChanged(nameof(LocalIconCoveredCount));
        OnPropertyChanged(nameof(PlaceholderOnlyCount));
        StartFullTestCommand.RaiseCanExecuteChanged();

        if (IsSelectPoolStage && IsCustomSetup)
            RefreshCustomFilter();
        else if (IsQuestionStage && _activeRound is not null)
            RebuildCurrentQuestionCards();
        else if (IsBoardStage && _boardRound is not null)
            RebuildBoardRows(_boardRound);
    }

    private void RebuildShowcase()
    {
        ShowcaseItems.Clear();
        if (_catalog is null || _catalog.Entries.Count == 0)
            return;

        var picks = _catalog.NamedEntries.Where(static e => e.HasLocalIcon).Take(16).ToList();
        if (picks.Count < 16)
        {
            var seen = new HashSet<string>(picks.Select(static e => e.StableId), StringComparer.Ordinal);
            foreach (var entry in _catalog.Entries)
            {
                if (seen.Add(entry.StableId))
                {
                    picks.Add(entry);
                    if (picks.Count == 16)
                        break;
                }
            }
        }

        foreach (var entry in picks)
            ShowcaseItems.Add(HeartpickCharacterCardVm.FromEntry(entry, decodeWidth: 96));
    }

    private void RebuildFilterDropdowns()
    {
        if (_catalog is null)
            return;

        _suppressCustomFilterRefresh = true;
        try
        {
            PopulateOptionList(GuildOptions, "阵营：全部", _catalog.Guilds, ref _selectedGuild, nameof(SelectedGuild));
            PopulateOptionList(SchoolOptions, "学校：全部", _catalog.Schools, ref _selectedSchool, nameof(SelectedSchool));
            PopulateOptionList(ElementOptions, "属性：全部", _catalog.Elements, ref _selectedElement, nameof(SelectedElement));
            PopulateOptionList(WeaponOptions, "武器：全部", _catalog.Weapons, ref _selectedWeapon, nameof(SelectedWeapon));
        }
        finally
        {
            _suppressCustomFilterRefresh = false;
        }
    }

    private void PopulateOptionList(
        ObservableCollection<HeartpickFilterOption> target,
        string allLabel,
        IReadOnlyDictionary<string, string> source,
        ref HeartpickFilterOption? selectedField,
        string propertyName)
    {
        var previousKey = selectedField?.Key ?? "";
        target.Clear();
        var allOpt = new HeartpickFilterOption("", allLabel);
        target.Add(allOpt);

        foreach (var kv in source)
            target.Add(new HeartpickFilterOption(kv.Key, kv.Value));

        selectedField = target.FirstOrDefault(o => string.Equals(o.Key, previousKey, StringComparison.Ordinal)) ?? allOpt;
        OnPropertyChanged(propertyName);
    }

    private void LoadPersistedState()
    {
        _isStateLoaded = true;
        try
        {
            var loaded = _toolStateStore.Load(BuiltInToolId, static () => new HeartpickToolState());
            _persistedState = HeartpickRoundCodec.RestoreState(loaded);
        }
        catch
        {
            _persistedState = new HeartpickToolState();
            StatusNotice = "上次进度无法读取。";
        }
        SyncPersistedSummaryProperties();
    }

    private void SavePersistedStateQuietly()
    {
        try
        {
            _persistedState.CatalogRevision = _catalog?.CatalogRevision ?? HeartpickFormat.DefaultCatalogRevision;
            _toolStateStore.Save(BuiltInToolId, _persistedState);
        }
        catch (Exception)
        {
            StatusNotice = "进度保存失败，请检查目录写入权限。";
        }
        SyncPersistedSummaryProperties();
    }

    private void SaveDraftQuietly(HeartpickRoundRecord draft)
    {
        var copy = draft.Clone();
        copy.SavedAtUtc = DateTimeOffset.UtcNow;
        _persistedState.Draft = copy;
        SavePersistedStateQuietly();
    }

    private void SyncPersistedSummaryProperties()
    {
        OnPropertyChanged(nameof(HasDraft));
        OnPropertyChanged(nameof(HasLastResult));
        OnPropertyChanged(nameof(DraftSummaryText));
        OnPropertyChanged(nameof(LastResultSummaryText));
        ResumeDraftCommand.RaiseCanExecuteChanged();
        ViewLastBoardCommand.RaiseCanExecuteChanged();
    }

    private List<int> GetSelectedQuickStars()
    {
        var list = new List<int>(5);
        if (QuickStar5) list.Add(5);
        if (QuickStar4) list.Add(4);
        if (QuickStar3) list.Add(3);
        if (QuickStar2) list.Add(2);
        if (QuickStar1) list.Add(1);
        return list;
    }

    private List<int>? GetSelectedCustomStars()
    {
        var list = new List<int>(5);
        if (CustomStar5) list.Add(5);
        if (CustomStar4) list.Add(4);
        if (CustomStar3) list.Add(3);
        if (CustomStar2) list.Add(2);
        if (CustomStar1) list.Add(1);
        return list.Count > 0 ? list : null;
    }

    private void UpdateQuickPoolPreview()
    {
        if (_catalog is null)
        {
            QuickPreviewCount = 0;
            return;
        }

        var stars = GetSelectedQuickStars();
        if (stars.Count == 0)
        {
            QuickPreviewCount = 0;
            return;
        }

        var previewPool = _catalog.BuildQuickPool(stars, seed: 2, _persistedState.Result);
        QuickPreviewCount = previewPool.Count;
    }

    private void RefreshCustomFilterIfNeeded()
    {
        if (_suppressCustomFilterRefresh || !IsSelectPoolStage || !IsCustomSetup)
            return;
        RefreshCustomFilter();
    }

    public void RefreshCustomFilter()
    {
        if (_catalog is null)
            return;

        var criteria = new HeartpickFilterCriteria
        {
            Stars = GetSelectedCustomStars(),
            Guild = string.IsNullOrWhiteSpace(SelectedGuild?.Key) ? null : SelectedGuild.Key,
            School = string.IsNullOrWhiteSpace(SelectedSchool?.Key) ? null : SelectedSchool.Key,
            Element = string.IsNullOrWhiteSpace(SelectedElement?.Key) ? null : SelectedElement.Key,
            Weapon = string.IsNullOrWhiteSpace(SelectedWeapon?.Key) ? null : SelectedWeapon.Key,
            Query = SearchQuery,
            History = SelectedHistoryOption.Value
        };

        var history = HeartpickHistoryContext.FromRound(_persistedState.Result);
        var matched = _catalog.Filter(criteria, history);

        FilteredCustomItems.Clear();
        for (int i = 0; i < matched.Count; i++)
        {
            var entry = matched[i];
            bool selected = _selectedCustomIds.Contains(entry.StableId);
            FilteredCustomItems.Add(new HeartpickSelectableCharacterVm(entry, selected, OnCustomItemSelectionChanged));
        }

        NotifyCustomSelectionChanged();
    }

    private void OnCustomItemSelectionChanged(HeartpickSelectableCharacterVm item, bool isSelected)
    {
        if (isSelected)
            _selectedCustomIds.Add(item.StableId);
        else
            _selectedCustomIds.Remove(item.StableId);
        NotifyCustomSelectionChanged();
    }

    private void NotifyCustomSelectionChanged()
    {
        OnPropertyChanged(nameof(FilteredCustomCount));
        OnPropertyChanged(nameof(SelectedCustomCount));
        OnPropertyChanged(nameof(CanStartCustomTest));
        OnPropertyChanged(nameof(CustomSelectionSummary));
        StartCustomTestCommand.RaiseCanExecuteChanged();
        SelectAllFilteredCommand.RaiseCanExecuteChanged();
        InvertFilteredSelectionCommand.RaiseCanExecuteChanged();
        ClearCustomSelectionCommand.RaiseCanExecuteChanged();
    }

    private void StartNewRound(HeartpickRoundType type, IReadOnlyList<string> pool, int seed)
    {
        StatusNotice = "";
        var round = HeartpickEngine.CreateRound(type, pool, seed, _catalog?.CatalogRevision);
        round.SavedAtUtc = DateTimeOffset.UtcNow;
        ActivateRound(round, persistImmediately: true);
    }

    private void ActivateRound(HeartpickRoundRecord round, bool persistImmediately)
    {
        _activeRound = round;
        _activeSchedule = HeartpickEngine.Schedule(round);
        if (persistImmediately && !round.Finished)
            SaveDraftQuietly(round);

        LoadNextQuestion();
        CurrentStage = HeartpickStage.Question;
    }

    private void CommitRoundStep(HeartpickRoundRecord nextRound)
    {
        nextRound.SavedAtUtc = DateTimeOffset.UtcNow;
        if (nextRound.Finished)
        {
            CompleteActiveRound(nextRound);
            return;
        }

        _activeRound = nextRound;
        SaveDraftQuietly(nextRound);
        LoadNextQuestion();
    }

    private void CompleteActiveRound(HeartpickRoundRecord finishedRound)
    {
        _activeRound = null;
        _activeSchedule = null;
        _currentQuestionIds = [];
        _currentQuestionModel = null;
        CurrentQuestionCards.Clear();

        _persistedState.Result = finishedRound.Clone();
        _persistedState.Draft = null;
        SavePersistedStateQuietly();

        ShowBoard(finishedRound);
    }

    private void LoadNextQuestion()
    {
        if (_activeRound is null)
            return;

        _currentQuestionIds = HeartpickEngine.GetCurrentQuestion(_activeRound, out _currentQuestionModel, _activeSchedule);
        RebuildCurrentQuestionCards();
        NotifyQuestionStateChanged();
    }

    private void RebuildCurrentQuestionCards()
    {
        CurrentQuestionCards.Clear();
        if (_catalog is null)
            return;

        for (int i = 0; i < _currentQuestionIds.Count; i++)
        {
            var stableId = _currentQuestionIds[i];
            if (_catalog.TryGetByStableId(stableId, out var entry))
            {
                CurrentQuestionCards.Add(HeartpickCharacterCardVm.FromEntry(entry, decodeWidth: 160));
            }
            else
            {
                CurrentQuestionCards.Add(new HeartpickCharacterCardVm(
                    stableId,
                    "未知角色",
                    "",
                    "未知",
                    decodeWidth: 160));
            }
        }
    }

    private void NotifyQuestionStateChanged()
    {
        OnPropertyChanged(nameof(HasActiveQuestion));
        OnPropertyChanged(nameof(ActiveRound));
        OnPropertyChanged(nameof(ActivePoolCount));
        OnPropertyChanged(nameof(AnsweredCount));
        OnPropertyChanged(nameof(RatedCount));
        OnPropertyChanged(nameof(RoundTitle));
        OnPropertyChanged(nameof(QuestionProgressText));
        OnPropertyChanged(nameof(QuestionProgressPercent));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanFinishEarly));

        LikeAllCommand.RaiseCanExecuteChanged();
        TieAllCommand.RaiseCanExecuteChanged();
        IndifferentAllCommand.RaiseCanExecuteChanged();
        SkipQuestionCommand.RaiseCanExecuteChanged();
        UndoCommand.RaiseCanExecuteChanged();
        FinishEarlyCommand.RaiseCanExecuteChanged();
    }

    private void ShowBoard(HeartpickRoundRecord round)
    {
        _boardRound = round;
        RebuildBoardRows(round);
        CurrentStage = HeartpickStage.Board;
    }

    private void RebuildBoardRows(HeartpickRoundRecord round)
    {
        _boardStandings = HeartpickEngine.Standings(round, _catalog);
        BoardRows.Clear();

        for (int i = 0; i < _boardStandings.Count; i++)
        {
            var row = _boardStandings[i];
            string iconPath = "";
            string badge = HeartpickPlaceholderHelper.BuildBadgeText(row.DisplayName, stableId: row.StableId);

            if (_catalog is not null && _catalog.TryGetByStableId(row.StableId, out var entry))
            {
                iconPath = entry.IconPath;
                badge = HeartpickPlaceholderHelper.BuildBadgeText(entry);
            }

            BoardRows.Add(new HeartpickStandingRowVm(
                row.Rank,
                row.StableId,
                string.IsNullOrEmpty(iconPath) && row.DisplayName == row.StableId ? "未知角色" : row.DisplayName,
                row.Score,
                row.Range,
                iconPath,
                badge));
        }

        OnPropertyChanged(nameof(BoardRound));
        OnPropertyChanged(nameof(BoardTitle));
        if (IsBoardStage) NotifyBoardCommands();
    }

    private void NotifyBoardCommands()
    {
        OnPropertyChanged(nameof(CanRefine));
        OnPropertyChanged(nameof(CanExportBoard));
        StartRefineCommand.RaiseCanExecuteChanged();
        ExportBoardImageCommand.RaiseCanExecuteChanged();
    }

    private static string FormatRoundType(HeartpickRoundType type) => type switch
    {
        HeartpickRoundType.Quick => "快速测试",
        HeartpickRoundType.Full => "完整测试",
        HeartpickRoundType.Custom => "自定义测试",
        HeartpickRoundType.Refine => "榜单精排",
        _ => "心动测试"
    };

    private static int EstimateRoundSteps(int n, HeartpickRoundType type)
    {
        if (n <= 4)
            return Math.Max(1, n * (n - 1) / 2);
        return 2 * ((n + 3) / 4) + (type == HeartpickRoundType.Quick ? 10 : (n + 1) / 2);
    }
}
