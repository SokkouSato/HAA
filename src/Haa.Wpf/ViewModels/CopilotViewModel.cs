using System.Collections.ObjectModel;
using System.Windows.Media;
using Haa.Core.Formation;
using Haa.Core.Interface;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public sealed record NamedOption(string Key, string Label);

public sealed class CommunityOptionViewModel
{
    public string Id { get; }
    public string Label { get; }
    public ImageSource? Icon { get; }

    public CommunityOptionViewModel(string id, string label, string iconPath)
    {
        Id = id;
        Label = label;
        Icon = BitmapHelper.LoadFrozenBlackIcon(iconPath, 32);
    }
}

public sealed class TeamSlotViewModel : ObservableObject
{
    private readonly Func<FormationCatalog> _catalogProvider;
    private readonly Action<TeamSlotViewModel> _onPickCharacter;
    private readonly Action<TeamSlotViewModel> _onPickAr;
    private readonly Action<TeamSlotViewModel> _onClearCharacter;
    private readonly Action<TeamSlotViewModel> _onClearAr;
    private readonly Action<TeamSlotViewModel> _onSetSupport;

    private bool _isSupport;
    private string _characterKey = "";
    private int _variantId;
    private string _lowStarElement = "";
    private string _arId = "";
    private string _supportPreviewCharKey = "";
    private int _supportPreviewVariantId;
    private string _supportPreviewName = "";

    public int Position { get; }
    public bool IsLeader => Position == 1;
    public bool IsFrontLine => Position <= 4;
    public bool CanSetSupport => Position >= 2 && !IsSupport;

    public bool IsSupport
    {
        get => _isSupport;
        set
        {
            if (!SetProperty(ref _isSupport, value)) return;
            NotifyDisplayChanged();
        }
    }

    public string CharacterKey
    {
        get => _characterKey;
        set
        {
            if (!SetProperty(ref _characterKey, value ?? "")) return;
            NotifyDisplayChanged();
        }
    }

    public int VariantId
    {
        get => _variantId;
        set
        {
            if (!SetProperty(ref _variantId, value)) return;
            NotifyDisplayChanged();
        }
    }

    public string LowStarElement
    {
        get => _lowStarElement;
        set
        {
            if (!SetProperty(ref _lowStarElement, value ?? "")) return;
            NotifyDisplayChanged();
        }
    }

    public string ArId
    {
        get => _arId;
        set
        {
            if (!SetProperty(ref _arId, value ?? "")) return;
            NotifyArChanged();
        }
    }

    public bool HasCharacter => !IsSupport && !string.IsNullOrWhiteSpace(CharacterKey);
    public bool HasAr => !IsSupport && !string.IsNullOrWhiteSpace(ArId);
    public bool HasDisplayIcon => CharacterIcon is not null;

    public ImageSource? CharacterIcon
    {
        get
        {
            if (IsSupport)
            {
                if (string.IsNullOrWhiteSpace(_supportPreviewCharKey)) return null;
                var sc = _catalogProvider().FindCharacter(_supportPreviewCharKey, _supportPreviewVariantId);
                return BitmapHelper.LoadFrozenIcon(sc?.IconPath, 112);
            }
            if (!HasCharacter) return null;
            var entry = _catalogProvider().FindCharacter(CharacterKey, VariantId, LowStarElement);
            return BitmapHelper.LoadFrozenIcon(entry?.IconPath, 112);
        }
    }

    public string CharacterTitle
    {
        get
        {
            if (IsSupport) return _supportPreviewName;
            if (!HasCharacter) return "";
            var entry = _catalogProvider().FindCharacter(CharacterKey, VariantId, LowStarElement);
            return entry?.DisplayTitle ?? $"{CharacterKey} #{VariantId:D2}";
        }
    }

    public string CharacterTooltip
    {
        get
        {
            if (IsSupport) return string.IsNullOrWhiteSpace(_supportPreviewName) ? "助战位" : $"助战：{_supportPreviewName}";
            if (!HasCharacter) return "选择角色";
            var entry = _catalogProvider().FindCharacter(CharacterKey, VariantId, LowStarElement);
            return entry is not null ? $"{entry.DisplayTitle}\n{entry.Subtitle}" : CharacterTitle;
        }
    }

    public ImageSource? ArIcon
    {
        get
        {
            if (!HasAr) return null;
            var ar = _catalogProvider().FindAr(ArId);
            return BitmapHelper.LoadFrozenIcon(ar?.IconPath, 112);
        }
    }

    public string ArTitle
    {
        get
        {
            if (!HasAr) return "";
            var ar = _catalogProvider().FindAr(ArId);
            return ar?.DisplayName ?? ArId;
        }
    }

    public string ArTooltip
    {
        get
        {
            if (IsSupport) return "助战 AR 由下方规则筛选";
            if (!HasAr) return "选择 AR";
            var ar = _catalogProvider().FindAr(ArId);
            return ar is not null && ar.HasDropBoost ? $"{ar.DisplayName}\n{ar.EffectSummary}" : ArTitle;
        }
    }

    public RelayCommand PickCharacterCommand { get; }
    public RelayCommand PickArCommand { get; }
    public RelayCommand ClearCharacterCommand { get; }
    public RelayCommand ClearArCommand { get; }
    public RelayCommand SetAsSupportCommand { get; }

    public TeamSlotViewModel(
        int position,
        Func<FormationCatalog> catalogProvider,
        Action<TeamSlotViewModel> onPickCharacter,
        Action<TeamSlotViewModel> onPickAr,
        Action<TeamSlotViewModel> onClearCharacter,
        Action<TeamSlotViewModel> onClearAr,
        Action<TeamSlotViewModel> onSetSupport)
    {
        Position = position;
        _catalogProvider = catalogProvider;
        _onPickCharacter = onPickCharacter;
        _onPickAr = onPickAr;
        _onClearCharacter = onClearCharacter;
        _onClearAr = onClearAr;
        _onSetSupport = onSetSupport;

        PickCharacterCommand = new RelayCommand(() => _onPickCharacter(this), () => !IsSupport);
        PickArCommand = new RelayCommand(() => _onPickAr(this), () => !IsSupport);
        ClearCharacterCommand = new RelayCommand(() => _onClearCharacter(this), () => HasCharacter);
        ClearArCommand = new RelayCommand(() => _onClearAr(this), () => HasAr);
        SetAsSupportCommand = new RelayCommand(() => _onSetSupport(this), () => CanSetSupport);
    }

    public void UpdateSupportPreview(string charKey, int variantId, string name)
    {
        _supportPreviewCharKey = charKey ?? "";
        _supportPreviewVariantId = variantId;
        _supportPreviewName = name ?? "";
        if (IsSupport)
            NotifyDisplayChanged();
    }

    public void ApplyFromModel(TeamSlotConfig model)
    {
        _isSupport = model.IsSupport;
        _characterKey = model.CharacterKey;
        _variantId = model.VariantId;
        _lowStarElement = model.LowStarElement;
        _arId = model.ArId;
        NotifyDisplayChanged();
        NotifyArChanged();
    }

    public TeamSlotConfig ToModel() => new()
    {
        Position = Position,
        IsSupport = IsSupport,
        CharacterKey = IsSupport ? "" : CharacterKey,
        VariantId = IsSupport ? 0 : VariantId,
        LowStarElement = IsSupport ? "" : LowStarElement,
        ArId = IsSupport ? "" : ArId,
    };

    internal void NotifyCatalogReady()
    {
        NotifyDisplayChanged();
        NotifyArChanged();
    }

    private void NotifyDisplayChanged()
    {
        OnPropertyChanged(nameof(IsSupport));
        OnPropertyChanged(nameof(CanSetSupport));
        OnPropertyChanged(nameof(HasCharacter));
        OnPropertyChanged(nameof(HasAr));
        OnPropertyChanged(nameof(HasDisplayIcon));
        OnPropertyChanged(nameof(CharacterIcon));
        OnPropertyChanged(nameof(CharacterTitle));
        OnPropertyChanged(nameof(CharacterTooltip));
        OnPropertyChanged(nameof(ArIcon));
        OnPropertyChanged(nameof(ArTitle));
        OnPropertyChanged(nameof(ArTooltip));
        PickCharacterCommand.RaiseCanExecuteChanged();
        PickArCommand.RaiseCanExecuteChanged();
        ClearCharacterCommand.RaiseCanExecuteChanged();
        ClearArCommand.RaiseCanExecuteChanged();
        SetAsSupportCommand.RaiseCanExecuteChanged();
    }

    private void NotifyArChanged()
    {
        OnPropertyChanged(nameof(HasAr));
        OnPropertyChanged(nameof(ArIcon));
        OnPropertyChanged(nameof(ArTitle));
        OnPropertyChanged(nameof(ArTooltip));
        ClearArCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>
/// One simple support filter row (plain AND condition: Field [Op] [Value]).
/// Complex boolean/regex conditions belong in the dedicated Custom Filter Expression mode.
/// </summary>
public sealed class SupportRuleRowViewModel : ObservableObject
{
    public static readonly IReadOnlyList<NamedOption> FieldOptions =
    [
        new("character", "角色"),
        new("ar", "AR"),
        new("ar_effect", "AR效果"),
        new("element", "属性"),
        new("ATK", "ATK"),
        new("HP", "HP"),
        new("Level", "等级"),
        new("Skill", "技能"),
        new("S.A.Lv", "神器"),
        new("AR_Lv", "AR等级"),
        new("SATK", "种子ATK"),
        new("SHP", "种子HP"),
        new("SLevel", "种子等级"),
        new("SSkill", "种子技能"),
        new("is_friend", "战友"),
    ];

    public static readonly IReadOnlyList<NamedOption> OperatorOptions =
    [
        new("gte", "≥"),
        new("gt", ">"),
        new("lte", "≤"),
        new("lt", "<"),
        new("eq", "="),
    ];

    public static readonly IReadOnlyList<NamedOption> ArEffectOptions =
    [
        new("any_drop", "任意掉落"),
        new("coin", "金币"),
        new("flower", "花朵"),
        new("seed", "种子"),
        new("ar", "AR币"),
        new("point", "战友点"),
        new("character_exp", "角色经验"),
        new("user_exp", "玩家经验"),
        new("community_change", "工会装饰"),
        new("community_update", "工会强化"),
    ];

    public static readonly IReadOnlyList<NamedOption> ElementOptions =
    [
        new("fire", "火"), new("water", "水"), new("wood", "木"),
        new("light", "天"), new("dark", "冥"), new("evil", "魔"),
        new("hero", "英雄"), new("world", "世界"), new("all", "全"),
        new("zero", "零"), new("infinity", "无限"), new("default", "FREE"),
    ];

    private static readonly HashSet<string> NumericFields = new(StringComparer.Ordinal)
    {
        "ATK", "HP", "Level", "Skill", "S.A.Lv", "AR_Lv", "SATK", "SHP", "SLevel", "SSkill",
    };

    private readonly Func<FormationCatalog> _catalogProvider;
    private readonly Action _onChanged;
    private readonly Action<SupportRuleRowViewModel> _onRemoveRow;
    private readonly Action<SupportRuleRowViewModel> _onPickCharacter;
    private readonly Action<SupportRuleRowViewModel> _onPickAr;

    private string _field = "ATK";
    private string _op = "gte";
    private string _value = "7000";
    private int _variantId;
    private string _element = "";
    private bool _suppressPickOnFieldChange;

    public string Field
    {
        get => _field;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _field, next)) return;

            if (!_suppressPickOnFieldChange)
            {
                if (next == "character")
                {
                    _op = "eq";
                    _onPickCharacter(this);
                }
                else if (next == "ar")
                {
                    _op = "eq";
                    _onPickAr(this);
                }
                else if (next == "ar_effect")
                {
                    _op = "eq";
                    if (!ArEffectOptions.Any(o => o.Key == _value)) _value = "any_drop";
                }
                else if (next == "element")
                {
                    _op = "eq";
                    if (!ElementOptions.Any(o => o.Key == _value)) _value = "fire";
                }
                else if (next == "is_friend")
                {
                    _op = "eq";
                    _value = "true";
                }
                else if (NumericFields.Contains(next))
                {
                    if (!OperatorOptions.Any(o => o.Key == _op)) _op = "gte";
                    if (!int.TryParse(_value, out _)) _value = "7000";
                }
            }

            NotifyFieldState();
            _onChanged();
        }
    }

    public string Op
    {
        get => _op;
        set
        {
            if (!SetProperty(ref _op, value ?? "gte")) return;
            _onChanged();
        }
    }

    public string Value
    {
        get => _value;
        set
        {
            if (!SetProperty(ref _value, value ?? "")) return;
            NotifyCardPreview();
            _onChanged();
        }
    }

    public int VariantId
    {
        get => _variantId;
        set
        {
            if (!SetProperty(ref _variantId, value)) return;
            NotifyCardPreview();
            _onChanged();
        }
    }

    public string Element
    {
        get => _element;
        set
        {
            if (!SetProperty(ref _element, value ?? "")) return;
            NotifyCardPreview();
            _onChanged();
        }
    }

    public bool IsCharacterField => Field == "character";
    public bool IsArField => Field == "ar";
    public bool IsArEffectField => Field == "ar_effect";
    public bool IsElementField => Field == "element";
    public bool IsNumericField => NumericFields.Contains(Field);
    public bool IsFriendField => Field == "is_friend";
    public bool HasInlineCard => (IsCharacterField || IsArField) && CardIcon is not null;

    public string InlineCardPrefix => IsCharacterField ? "角色" : "AR";

    public ImageSource? CardIcon
    {
        get
        {
            if (IsCharacterField && !string.IsNullOrWhiteSpace(Value))
            {
                var c = _catalogProvider().FindCharacter(Value, VariantId, Element);
                return BitmapHelper.LoadFrozenIcon(c?.IconPath, 48);
            }
            if (IsArField && !string.IsNullOrWhiteSpace(Value))
            {
                var ar = _catalogProvider().FindAr(Value);
                return BitmapHelper.LoadFrozenIcon(ar?.IconPath, 48);
            }
            return null;
        }
    }

    public string CardTooltip
    {
        get
        {
            if (IsCharacterField && !string.IsNullOrWhiteSpace(Value))
            {
                var c = _catalogProvider().FindCharacter(Value, VariantId, Element);
                return c is not null
                    ? (VariantId > 0 ? c.DisplayTitle : c.DisplayNameZh)
                    : Value;
            }
            if (IsArField && !string.IsNullOrWhiteSpace(Value))
            {
                var ar = _catalogProvider().FindAr(Value);
                return ar?.DisplayName ?? Value;
            }
            return "";
        }
    }

    public RelayCommand RemoveRowCommand { get; }
    public RelayCommand PickCardCommand { get; }

    public SupportRuleRowViewModel(
        Func<FormationCatalog> catalogProvider,
        Action onChanged,
        Action<SupportRuleRowViewModel> onRemoveRow,
        Action<SupportRuleRowViewModel> onPickCharacter,
        Action<SupportRuleRowViewModel> onPickAr)
    {
        _catalogProvider = catalogProvider;
        _onChanged = onChanged;
        _onRemoveRow = onRemoveRow;
        _onPickCharacter = onPickCharacter;
        _onPickAr = onPickAr;

        RemoveRowCommand = new RelayCommand(() => _onRemoveRow(this));
        PickCardCommand = new RelayCommand(() =>
        {
            if (IsCharacterField) _onPickCharacter(this);
            else if (IsArField) _onPickAr(this);
        });
    }

    public void ApplyFromModel(SupportFilterBlock block)
    {
        _suppressPickOnFieldChange = true;
        try
        {
            _field = string.IsNullOrWhiteSpace(block.Field) ? "ATK" : block.Field;
            _op = string.IsNullOrWhiteSpace(block.Op) ? "gte" : block.Op;
            _value = block.Value ?? "";
            _variantId = block.VariantId;
            _element = block.Element ?? "";
            NotifyFieldState();
        }
        finally
        {
            _suppressPickOnFieldChange = false;
        }
    }

    public SupportFilterBlock? ToModel()
    {
        if (string.IsNullOrWhiteSpace(Field))
            return null;

        if ((IsCharacterField || IsArField || IsArEffectField || IsElementField) && string.IsNullOrWhiteSpace(Value))
            return null;

        return new SupportFilterBlock
        {
            Indent = 0,
            IsOr = false,
            IsNot = false,
            Field = Field,
            Op = IsNumericField ? (OperatorOptions.Any(o => o.Key == Op) ? Op : "gte") : "eq",
            Value = IsFriendField ? "true" : (Value ?? "").Trim(),
            VariantId = IsCharacterField ? VariantId : 0,
            Element = IsCharacterField ? Element : "",
        };
    }

    private void NotifyFieldState()
    {
        OnPropertyChanged(nameof(Field));
        OnPropertyChanged(nameof(Op));
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(IsCharacterField));
        OnPropertyChanged(nameof(IsArField));
        OnPropertyChanged(nameof(IsArEffectField));
        OnPropertyChanged(nameof(IsElementField));
        OnPropertyChanged(nameof(IsNumericField));
        OnPropertyChanged(nameof(IsFriendField));
        NotifyCardPreview();
    }

    internal void NotifyCatalogReady() => NotifyCardPreview();

    private void NotifyCardPreview()
    {
        OnPropertyChanged(nameof(CardIcon));
        OnPropertyChanged(nameof(HasInlineCard));
        OnPropertyChanged(nameof(InlineCardPrefix));
        OnPropertyChanged(nameof(CardTooltip));
    }
}

/// <summary>
/// Clean MAA-style visual "战斗配队" (2-Row Square Formation + Simple/Custom-Regex Support Rules + Validated Fight Script).
/// </summary>
public sealed class CopilotViewModel : ObservableObject
{
    public static readonly IReadOnlyList<NamedOption> TieBreakerOptions =
    [
        new("atk", "最高 ATK"),
        new("hp", "最高 HP"),
        new("level", "最高等级"),
        new("skill", "最高技能"),
        new("sa_lv", "最高神器"),
        new("ar_lv", "最高 AR 等级"),
        new("hp_plus_atk", "最高 HP + ATK"),
        new("expression", "自定义"),
    ];

    public static readonly IReadOnlyList<NamedOption> NoMatchFallbackOptions =
    [
        new("best_score", "按上方排序选最优"),
        new("highest_atk", "选最高 ATK"),
        new("best_partial", "选最接近条件"),
        new("first", "选首位助战"),
        new("fail", "停止并报错"),
    ];

    private readonly string _appRoot;
    private readonly IDialogService _dialogs;
    private readonly ICharacterCatalogService _catalogService;
    private FormationCatalog? _catalog;
    private readonly Action? _onPresetsChanged;
    private readonly ObservableCollection<CommunityOptionViewModel> _communityOptions = [];

    private PresetSummary? _selectedPreset;
    private TeamPresetDocument _workingDoc = TeamPresetDocument.CreateDefault();
    private string _currentFileName = "my_team.json";
    private string _statusMessage = "";
    private bool _isTeamSectionExpanded = true;
    private bool _isSupportRuleExpanded;
    private bool _isAdvancedSectionExpanded;
    private bool _isLoadingDoc;
    private string _rawJsonPreview = "";
    private string _selectedCommunityId = "";
    private int _searchLevelCount = 3;
    private int _maxPagesPerTab = 5;
    private bool _useCustomFilterExpression;
    private string _filterExpression = "";
    private string _tieBreakerMode = "atk";
    private string _sortExpression = "0.4 * HP + 0.6 * ATK";
    private string _noMatchFallbackMode = "highest_atk";
    private string _fightScriptText = "";
    private string _fightScriptError = "";

    public ObservableCollection<PresetSummary> Presets { get; } = [];
    public ObservableCollection<TeamSlotViewModel> FrontSlots { get; } = [];
    public ObservableCollection<TeamSlotViewModel> SubSlots { get; } = [];
    public ObservableCollection<CommunityOptionViewModel> CommunityOptions
    {
        get
        {
            EnsureCatalogLoaded();
            return _communityOptions;
        }
    }
    public ObservableCollection<SupportRuleRowViewModel> RuleRows { get; } = [];

    public bool IsCatalogLoaded => _catalog is not null;
    public FormationCatalog Catalog => EnsureCatalogLoaded();

    public CopilotViewModel(
        string appRoot,
        IDialogService dialogs,
        Action? onPresetsChanged = null,
        ICharacterCatalogService? catalogService = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _dialogs = dialogs;
        _onPresetsChanged = onPresetsChanged;
        _catalogService = catalogService ?? new CharacterCatalogService(_appRoot);

        for (int pos = 1; pos <= 6; pos++)
        {
            var slotVm = new TeamSlotViewModel(
                pos,
                EnsureCatalogLoaded,
                OnPickSlotCharacter,
                OnPickSlotAr,
                OnClearSlotCharacter,
                OnClearSlotAr,
                OnSetSlotAsSupport);
            if (pos <= 4) FrontSlots.Add(slotVm);
            else SubSlots.Add(slotVm);
        }

        RefreshCommand = new RelayCommand(Refresh);
        CopyDiagnosticsCommand = new RelayCommand(CopyDiagnostics);
        NewPresetCommand = new RelayCommand(CreateNewPreset);
        SavePresetCommand = new RelayCommand(SaveCurrentPreset);
        SaveAsPresetCommand = new RelayCommand(SaveAsNewPreset);
        DeletePresetCommand = new RelayCommand(DeleteSelectedPreset, () => SelectedPreset is { IsUserCustom: true });
        SharePresetCommand = new RelayCommand(OpenShareDialog);
        ImportPresetCommand = new RelayCommand(OpenImportDialog);
        AddRuleRowCommand = new RelayCommand(AddRuleRow);
        FillFightTemplateCommand = new RelayCommand(FillFightTemplate);
        FormatFightScriptCommand = new RelayCommand(FormatFightScript);
        ClearFightScriptCommand = new RelayCommand(() => FightScriptText = "");

        Refresh();
    }

    public FormationCatalog EnsureCatalogLoaded()
    {
        var loaded = _catalogService.GetCatalog();
        if (ReferenceEquals(_catalog, loaded))
            return loaded;

        _catalog = loaded;
        _communityOptions.Clear();
        _communityOptions.Add(new CommunityOptionViewModel("", "不指定", ""));
        foreach (var c in loaded.Communities)
            _communityOptions.Add(new CommunityOptionViewModel(c.Id, c.DisplayNameZh, c.IconPath));

        RefreshDerivedPreviews();
        foreach (var slot in AllSlots)
            slot.NotifyCatalogReady();
        foreach (var row in RuleRows)
            row.NotifyCatalogReady();

        OnPropertyChanged(nameof(IsCatalogLoaded));
        OnPropertyChanged(nameof(Catalog));
        return loaded;
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CopyDiagnosticsCommand { get; }
    public RelayCommand NewPresetCommand { get; }
    public RelayCommand SavePresetCommand { get; }
    public RelayCommand SaveAsPresetCommand { get; }
    public RelayCommand DeletePresetCommand { get; }
    public RelayCommand SharePresetCommand { get; }
    public RelayCommand ImportPresetCommand { get; }
    public RelayCommand AddRuleRowCommand { get; }
    public RelayCommand FillFightTemplateCommand { get; }
    public RelayCommand FormatFightScriptCommand { get; }
    public RelayCommand ClearFightScriptCommand { get; }

    public PresetSummary? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!SetProperty(ref _selectedPreset, value)) return;
            CopyDiagnosticsCommand.RaiseCanExecuteChanged();
            DeletePresetCommand.RaiseCanExecuteChanged();
            if (value is not null)
                LoadPresetSummary(value);
        }
    }

    public string PresetName
    {
        get => _workingDoc.Name;
        set
        {
            var v = value ?? "";
            if (_workingDoc.Name == v) return;
            _workingDoc.Name = v;
            OnPropertyChanged();
            MarkDirtyAndRefreshPreview();
        }
    }

    public string PresetDescription
    {
        get => _workingDoc.Description;
        set
        {
            var v = value ?? "";
            if (_workingDoc.Description == v) return;
            _workingDoc.Description = v;
            OnPropertyChanged();
            MarkDirtyAndRefreshPreview();
        }
    }

    public string SelectedCommunityId
    {
        get => _selectedCommunityId;
        set
        {
            if (!SetProperty(ref _selectedCommunityId, value ?? "")) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    /// <summary>Numeric search level 1..12 (1 = FREE only, N = first N tabs, 12 = all 12 attribute tabs).</summary>
    public int SearchLevelCount
    {
        get => _searchLevelCount;
        set
        {
            var clamped = Math.Clamp(value, 1, 12);
            if (!SetProperty(ref _searchLevelCount, clamped)) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    public int MaxPagesPerTab
    {
        get => _maxPagesPerTab;
        set
        {
            var clamped = Math.Clamp(value, 1, 11);
            if (!SetProperty(ref _maxPagesPerTab, clamped)) return;
            OnPropertyChanged(nameof(SwipesPerTab));
            MarkDirtyAndRefreshPreview();
        }
    }

    /// <summary>Number of downward swipes per attribute tab (0 = top screen only, N = N+1 screens).</summary>
    public int SwipesPerTab
    {
        get => Math.Max(0, _maxPagesPerTab - 1);
        set => MaxPagesPerTab = Math.Clamp(value, 0, 10) + 1;
    }

    public bool UseCustomFilterExpression
    {
        get => _useCustomFilterExpression;
        set
        {
            if (!SetProperty(ref _useCustomFilterExpression, value)) return;
            OnPropertyChanged(nameof(IsSimpleFilterMode));
            OnPropertyChanged(nameof(IsFilterExpressionValid));
            OnPropertyChanged(nameof(FilterExpressionError));
            OnPropertyChanged(nameof(HasFilterExpressionError));
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsSimpleFilterMode => !UseCustomFilterExpression;

    public string FilterExpression
    {
        get => _filterExpression;
        set
        {
            if (!SetProperty(ref _filterExpression, value ?? "")) return;
            OnPropertyChanged(nameof(IsFilterExpressionValid));
            OnPropertyChanged(nameof(FilterExpressionError));
            OnPropertyChanged(nameof(HasFilterExpressionError));
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsFilterExpressionValid => !UseCustomFilterExpression || SupportFilterExpressionEvaluator.Evaluate(FilterExpression).IsValid;

    public string FilterExpressionError
    {
        get
        {
            if (!UseCustomFilterExpression) return "";
            var res = SupportFilterExpressionEvaluator.Evaluate(FilterExpression);
            return res.IsValid ? "" : res.Error;
        }
    }

    public bool HasFilterExpressionError => !string.IsNullOrEmpty(FilterExpressionError);

    public string TieBreakerMode
    {
        get => _tieBreakerMode;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "atk" : value;
            if (!SetProperty(ref _tieBreakerMode, next)) return;
            OnPropertyChanged(nameof(IsCustomTieBreaker));
            OnPropertyChanged(nameof(IsFormulaValid));
            OnPropertyChanged(nameof(FormulaErrorMessage));
            OnPropertyChanged(nameof(HasFormulaError));
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsCustomTieBreaker => string.Equals(TieBreakerMode, "expression", StringComparison.OrdinalIgnoreCase);

    public string SortExpression
    {
        get => _sortExpression;
        set
        {
            if (!SetProperty(ref _sortExpression, value ?? "")) return;
            OnPropertyChanged(nameof(IsFormulaValid));
            OnPropertyChanged(nameof(FormulaErrorMessage));
            OnPropertyChanged(nameof(HasFormulaError));
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsFormulaValid => !IsCustomTieBreaker || SupportFormulaEvaluator.Evaluate(SortExpression).IsValid;

    public string FormulaErrorMessage
    {
        get
        {
            if (!IsCustomTieBreaker) return "";
            var res = SupportFormulaEvaluator.Evaluate(SortExpression);
            return res.IsValid ? "" : res.Error;
        }
    }

    public bool HasFormulaError => !string.IsNullOrEmpty(FormulaErrorMessage);

    public string NoMatchFallbackMode
    {
        get => _noMatchFallbackMode;
        set
        {
            var next = TeamPresetDocument.NormalizeFallbackMode(value);
            if (!SetProperty(ref _noMatchFallbackMode, next)) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    public string FightScriptText
    {
        get => _fightScriptText;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _fightScriptText, next)) return;
            ValidateFightScript(next);
            MarkDirtyAndRefreshPreview();
        }
    }

    public string FightScriptError
    {
        get => _fightScriptError;
        private set
        {
            if (SetProperty(ref _fightScriptError, value))
                OnPropertyChanged(nameof(HasFightScriptError));
        }
    }

    public bool HasFightScriptError => !string.IsNullOrEmpty(FightScriptError);
    public bool IsFightScriptValid => !HasFightScriptError;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsTeamSectionExpanded
    {
        get => _isTeamSectionExpanded;
        set => SetProperty(ref _isTeamSectionExpanded, value);
    }

    public bool IsSupportRuleExpanded
    {
        get => _isSupportRuleExpanded;
        set => SetProperty(ref _isSupportRuleExpanded, value);
    }

    public bool IsAdvancedSectionExpanded
    {
        get => _isAdvancedSectionExpanded;
        set
        {
            if (!SetProperty(ref _isAdvancedSectionExpanded, value)) return;
            OnPropertyChanged(nameof(ShowFightEditor));
            OnPropertyChanged(nameof(ShowRawJson));
        }
    }

    private bool _isAdvancedJsonTab;
    public bool IsAdvancedJsonTab
    {
        get => _isAdvancedJsonTab;
        set
        {
            if (!SetProperty(ref _isAdvancedJsonTab, value)) return;
            OnPropertyChanged(nameof(IsAdvancedFightTab));
        }
    }

    public bool IsAdvancedFightTab
    {
        get => !_isAdvancedJsonTab;
        set => IsAdvancedJsonTab = !value;
    }

    public bool ShowFightEditor
    {
        get => _isAdvancedSectionExpanded;
        set => IsAdvancedSectionExpanded = value;
    }

    public bool ShowRawJson
    {
        get => _isAdvancedSectionExpanded;
        set => IsAdvancedSectionExpanded = value;
    }

    public string RawJsonPreview
    {
        get => _rawJsonPreview;
        private set => SetProperty(ref _rawJsonPreview, value);
    }

    public string InfoViewHint
    {
        get
        {
            var rule = BuildRuleFromUi();
            var (info1, info2) = rule.GetRequiredInfoViews();
            if (info1 && info2) return "信息1 / 信息2";
            if (info1) return "信息1";
            return "信息2";
        }
    }

    public void Refresh()
    {
        var previousId = SelectedPreset?.Id;
        var list = PresetRepository.ListPresets(_appRoot);

        Presets.Clear();
        foreach (var p in list)
            Presets.Add(p);

        var next = Presets.FirstOrDefault(p => string.Equals(p.Id, previousId, StringComparison.OrdinalIgnoreCase))
                   ?? Presets.FirstOrDefault();

        _selectedPreset = null;
        OnPropertyChanged(nameof(SelectedPreset));
        SelectedPreset = next;

        if (next is null)
            LoadDocument(TeamPresetDocument.CreateDefault("我的配队"), "my_team.json");
    }

    private IEnumerable<TeamSlotViewModel> AllSlots => FrontSlots.Concat(SubSlots);

    private void LoadPresetSummary(PresetSummary summary)
    {
        try
        {
            var raw = File.ReadAllText(summary.FullPath);
            var doc = TeamPresetDocument.FromJson(raw, Path.GetFileNameWithoutExtension(summary.FileName));
            LoadDocument(doc, summary.FileName);
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            StatusMessage = $"载入失败：{ex.Message}";
        }
    }

    public void LoadDocument(TeamPresetDocument doc, string fileName)
    {
        _isLoadingDoc = true;
        try
        {
            _workingDoc = doc;
            _currentFileName = string.IsNullOrWhiteSpace(fileName) ? "my_team.json" : fileName;

            foreach (var slotVm in AllSlots)
            {
                var modelSlot = doc.Slots.FirstOrDefault(s => s.Position == slotVm.Position)
                                ?? new TeamSlotConfig { Position = slotVm.Position };
                slotVm.ApplyFromModel(modelSlot);
            }

            _selectedCommunityId = doc.Community ?? "";
            var rule = doc.SupportRule ?? new SupportRuleConfig();
            _searchLevelCount = Math.Clamp(rule.SearchLevelCount, 1, 12);
            _maxPagesPerTab = Math.Clamp(rule.MaxPagesPerTab, 1, 11);
            _useCustomFilterExpression = rule.UseCustomFilterExpression;
            _filterExpression = rule.FilterExpression ?? "";
            _tieBreakerMode = NormalizeTieBreakerMode(rule.SortMode);
            _sortExpression = string.IsNullOrWhiteSpace(rule.SortExpression) ? "0.4 * HP + 0.6 * ATK" : rule.SortExpression;
            _noMatchFallbackMode = TeamPresetDocument.NormalizeFallbackMode(rule.FallbackMode);

            _fightScriptText = FightActionValidator.FormatNode(doc.FightNode);
            ValidateFightScript(_fightScriptText);

            RuleRows.Clear();
            foreach (var f in rule.Filters)
            {
                if (string.IsNullOrWhiteSpace(f.Field)) continue;
                var row = new SupportRuleRowViewModel(
                    EnsureCatalogLoaded, MarkDirtyAndRefreshPreview, RemoveRuleRow, PickRowCharacter, PickRowAr);
                row.ApplyFromModel(f);
                RuleRows.Add(row);
            }

            OnPropertyChanged(nameof(PresetName));
            OnPropertyChanged(nameof(PresetDescription));
            OnPropertyChanged(nameof(SelectedCommunityId));
            OnPropertyChanged(nameof(SearchLevelCount));
            OnPropertyChanged(nameof(MaxPagesPerTab));
            OnPropertyChanged(nameof(SwipesPerTab));
            OnPropertyChanged(nameof(UseCustomFilterExpression));
            OnPropertyChanged(nameof(IsSimpleFilterMode));
            OnPropertyChanged(nameof(FilterExpression));
            OnPropertyChanged(nameof(IsFilterExpressionValid));
            OnPropertyChanged(nameof(FilterExpressionError));
            OnPropertyChanged(nameof(HasFilterExpressionError));
            OnPropertyChanged(nameof(TieBreakerMode));
            OnPropertyChanged(nameof(IsCustomTieBreaker));
            OnPropertyChanged(nameof(SortExpression));
            OnPropertyChanged(nameof(NoMatchFallbackMode));
            OnPropertyChanged(nameof(IsFormulaValid));
            OnPropertyChanged(nameof(FormulaErrorMessage));
            OnPropertyChanged(nameof(HasFormulaError));
            OnPropertyChanged(nameof(FightScriptText));
        }
        finally
        {
            _isLoadingDoc = false;
        }

        RefreshDerivedPreviews();
    }

    private static string NormalizeTieBreakerMode(string? mode)
    {
        var m = (mode ?? "atk").Trim().ToLowerInvariant();
        return TieBreakerOptions.Any(o => o.Key == m) ? m : "atk";
    }

    public TeamPresetDocument BuildDocumentFromUi()
    {
        _workingDoc.Slots = AllSlots.Select(s => s.ToModel()).ToList();
        _workingDoc.Community = SelectedCommunityId;
        _workingDoc.SupportRule = BuildRuleFromUi();
        var fightRes = FightActionValidator.Validate(_fightScriptText);
        if (fightRes.IsValid)
            _workingDoc.FightNode = fightRes.ParsedNode?.DeepClone();
        return _workingDoc;
    }

    public SupportRuleConfig BuildRuleFromUi()
    {
        var filters = RuleRows
            .Select(r => r.ToModel())
            .Where(f => f is not null)
            .Cast<SupportFilterBlock>()
            .ToList();

        return new SupportRuleConfig
        {
            SearchLevelCount = Math.Clamp(SearchLevelCount, 1, 12),
            MaxPagesPerTab = Math.Clamp(MaxPagesPerTab, 1, 11),
            FriendMode = "prefer_friend",
            MatchLogic = UseCustomFilterExpression ? "OR" : "AND",
            UseCustomFilterExpression = UseCustomFilterExpression,
            FilterExpression = (FilterExpression ?? "").Trim(),
            Filters = filters,
            SortMode = TieBreakerMode,
            SortExpression = SortExpression,
            SortDescending = true,
            FallbackMode = TeamPresetDocument.NormalizeFallbackMode(NoMatchFallbackMode),
        };
    }

    /// <summary>Adds a plain AND condition row (defaults to ATK ≥ 7000).</summary>
    public void AddRuleRow()
    {
        var row = new SupportRuleRowViewModel(
            EnsureCatalogLoaded, MarkDirtyAndRefreshPreview, RemoveRuleRow, PickRowCharacter, PickRowAr);
        row.ApplyFromModel(new SupportFilterBlock
        {
            Field = "ATK",
            Op = "gte",
            Value = "7000",
        });
        RuleRows.Add(row);
        MarkDirtyAndRefreshPreview();
    }

    private void RemoveRuleRow(SupportRuleRowViewModel row)
    {
        if (RuleRows.Remove(row))
            MarkDirtyAndRefreshPreview();
    }

    private void PickRowCharacter(SupportRuleRowViewModel row)
    {
        var res = _dialogs.PickCharacterCard(EnsureCatalogLoaded(), "选择角色", allowClear: !string.IsNullOrWhiteSpace(row.Value));
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            row.Value = "";
            row.VariantId = 0;
            row.Element = "";
            return;
        }
        if (res.Selected is null) return;
        row.Value = res.Selected.Key;
        row.VariantId = res.Selected.IsLowStar ? 0 : res.Selected.VariantId;
        row.Element = res.Selected.IsLowStar ? res.Selected.LowStarElement : "";
    }

    private void PickRowAr(SupportRuleRowViewModel row)
    {
        var res = _dialogs.PickArCard(EnsureCatalogLoaded(), "选择 AR", allowClear: !string.IsNullOrWhiteSpace(row.Value));
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            row.Value = "";
            return;
        }
        if (res.Selected is null) return;
        row.Value = res.Selected.Id;
    }

    private void ValidateFightScript(string raw)
    {
        var res = FightActionValidator.Validate(raw);
        FightScriptError = res.IsValid ? "" : res.Error;
    }

    private void FillFightTemplate()
    {
        FightScriptText = FightActionValidator.DefaultTemplate;
    }

    private void FormatFightScript()
    {
        var res = FightActionValidator.Validate(_fightScriptText);
        if (!res.IsValid)
        {
            FightScriptError = res.Error;
            _dialogs.ShowToast("格式错误", res.Error, isError: true, systemNotify: false);
            return;
        }
        FightScriptText = FightActionValidator.FormatNode(res.ParsedNode);
        _dialogs.ShowToast("HAA", "作战动作已格式化", systemNotify: false);
    }

    private void MarkDirtyAndRefreshPreview()
    {
        if (_isLoadingDoc) return;
        RefreshDerivedPreviews();
    }

    private void RefreshDerivedPreviews()
    {
        var rule = BuildRuleFromUi();
        var charFilter = rule.Filters.FirstOrDefault(f =>
            string.Equals(f.Field, "character", StringComparison.OrdinalIgnoreCase) &&
            !f.IsNot &&
            !string.IsNullOrWhiteSpace(f.Value));

        var supSlot = AllSlots.FirstOrDefault(s => s.IsSupport);
        if (supSlot is not null)
        {
            if (charFilter is not null)
            {
                var entry = _catalog?.FindCharacter(charFilter.Value, charFilter.VariantId, charFilter.Element);
                var title = entry is not null
                    ? (charFilter.VariantId > 0 ? entry.DisplayTitle : entry.DisplayNameZh)
                    : charFilter.Value;
                supSlot.UpdateSupportPreview(charFilter.Value, charFilter.VariantId, title);
            }
            else
            {
                supSlot.UpdateSupportPreview("", 0, "");
            }
        }

        RawJsonPreview = BuildDocumentFromUi().ToJson(indented: true);
        OnPropertyChanged(nameof(InfoViewHint));
    }

    private void OnPickSlotCharacter(TeamSlotViewModel slot)
    {
        if (slot.IsSupport) return;
        var res = _dialogs.PickCharacterCard(EnsureCatalogLoaded(), "选择角色", allowClear: slot.HasCharacter);
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            OnClearSlotCharacter(slot);
            return;
        }
        if (res.Selected is null) return;
        slot.CharacterKey = res.Selected.Key;
        slot.VariantId = res.Selected.IsLowStar ? 0 : res.Selected.VariantId;
        slot.LowStarElement = res.Selected.IsLowStar ? res.Selected.LowStarElement : "";
        MarkDirtyAndRefreshPreview();
    }

    private void OnPickSlotAr(TeamSlotViewModel slot)
    {
        if (slot.IsSupport) return;
        var res = _dialogs.PickArCard(EnsureCatalogLoaded(), "选择 AR", allowClear: slot.HasAr);
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            OnClearSlotAr(slot);
            return;
        }
        if (res.Selected is null) return;
        slot.ArId = res.Selected.Id;
        MarkDirtyAndRefreshPreview();
    }

    private void OnClearSlotCharacter(TeamSlotViewModel slot)
    {
        slot.CharacterKey = "";
        slot.VariantId = 0;
        slot.LowStarElement = "";
        MarkDirtyAndRefreshPreview();
    }

    private void OnClearSlotAr(TeamSlotViewModel slot)
    {
        slot.ArId = "";
        MarkDirtyAndRefreshPreview();
    }

    private void OnSetSlotAsSupport(TeamSlotViewModel target)
    {
        if (target.IsLeader || target.IsSupport) return;
        var doc = BuildDocumentFromUi();
        doc.SetSupportPosition(target.Position);
        LoadDocument(doc, _currentFileName);
    }

    private void CreateNewPreset()
    {
        var name = _dialogs.PromptText("新建配队", "配队名称", "新配队");
        if (string.IsNullOrWhiteSpace(name)) return;
        var fileName = TeamPresetDocument.SanitizePresetFileName(name);
        var doc = TeamPresetDocument.CreateDefault(name.Trim());
        LoadDocument(doc, fileName);
        StatusMessage = "";
    }

    private bool ValidateBeforeExportOrSave()
    {
        if (!IsFilterExpressionValid)
        {
            _dialogs.Alert("自定义规则错误", FilterExpressionError, isError: true);
            return false;
        }
        if (!IsFormulaValid)
        {
            _dialogs.Alert("公式错误", FormulaErrorMessage, isError: true);
            return false;
        }
        if (!IsFightScriptValid)
        {
            _dialogs.Alert("作战动作格式错误", FightScriptError, isError: true);
            return false;
        }
        return true;
    }

    private void SaveCurrentPreset()
    {
        if (!ValidateBeforeExportOrSave()) return;

        var targetFile = _currentFileName;
        if (SelectedPreset is { IsUserCustom: false } || string.IsNullOrWhiteSpace(targetFile))
        {
            var suggested = string.IsNullOrWhiteSpace(PresetName) ? "custom_team" : PresetName;
            var prompted = _dialogs.PromptText("保存配队", "文件名", suggested);
            if (string.IsNullOrWhiteSpace(prompted)) return;
            targetFile = prompted;
        }

        PersistPreset(targetFile);
    }

    private void SaveAsNewPreset()
    {
        if (!ValidateBeforeExportOrSave()) return;

        var suggested = Path.GetFileNameWithoutExtension(_currentFileName);
        var prompted = _dialogs.PromptText("另存为", "文件名", string.IsNullOrWhiteSpace(suggested) ? PresetName : suggested);
        if (string.IsNullOrWhiteSpace(prompted)) return;
        PersistPreset(prompted);
    }

    private void PersistPreset(string rawFileName)
    {
        try
        {
            var doc = BuildDocumentFromUi();
            var savedPath = TeamPresetDocument.SaveUserPreset(_appRoot, rawFileName, doc);
            var savedName = Path.GetFileName(savedPath);
            Refresh();
            var match = Presets.FirstOrDefault(p => string.Equals(p.FileName, savedName, StringComparison.OrdinalIgnoreCase) && p.IsUserCustom);
            if (match is not null)
                SelectedPreset = match;
            _onPresetsChanged?.Invoke();
            StatusMessage = "";
            _dialogs.ShowToast("HAA", $"已保存配队：{savedName}", systemNotify: false);
        }
        catch (Exception ex)
        {
            _dialogs.ShowToast("保存失败", ex.Message, isError: true, systemNotify: false);
        }
    }

    private void DeleteSelectedPreset()
    {
        if (SelectedPreset is not { IsUserCustom: true } target) return;
        if (!_dialogs.Confirm("删除配队", $"确定删除「{target.RelativePath}」？"))
            return;

        if (TeamPresetDocument.DeleteUserPreset(_appRoot, target.FullPath))
        {
            Refresh();
            _onPresetsChanged?.Invoke();
            StatusMessage = "";
            _dialogs.ShowToast("HAA", $"已删除配队：{target.RelativePath}", systemNotify: false);
        }
    }

    private void OpenShareDialog()
    {
        if (!ValidateBeforeExportOrSave()) return;
        var doc = BuildDocumentFromUi();
        _dialogs.ShowTeamShareDialog(doc, _currentFileName);
    }

    private void OpenImportDialog()
    {
        var imported = _dialogs.ShowTeamImportDialog();
        if (imported is null) return;
        var suggestedFile = TeamPresetDocument.SanitizePresetFileName(string.IsNullOrWhiteSpace(imported.Name) ? "imported_team" : imported.Name);
        LoadDocument(imported, suggestedFile);
        StatusMessage = "";
        _dialogs.ShowToast("HAA", $"已导入配队：{imported.Name}", systemNotify: false);
    }

    private void CopyDiagnostics()
    {
        var text = SelectedPreset is not null
            ? $"预设：{SelectedPreset.RelativePath}\n来源：{(SelectedPreset.IsUserCustom ? "用户自定义" : "内置")}\n路径：{SelectedPreset.FullPath}\n\n{RawJsonPreview}"
            : $"预设：{_currentFileName}（未保存）\n\n{RawJsonPreview}";
        _dialogs.CopyToClipboard(text);
        _dialogs.ShowToast("HAA", "已复制 JSON 到剪贴板", systemNotify: false);
    }
}
