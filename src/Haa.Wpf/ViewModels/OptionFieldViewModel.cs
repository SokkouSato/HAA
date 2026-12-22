using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using Haa.Core.Config;
using Haa.Core.Interface;
using Haa.Core.Primitives;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public sealed class OptionCheckboxItemViewModel : ObservableObject
{
    private bool _isChecked;
    private readonly Action _onChanged;

    public string Name { get; }
    public string Label { get; }
    public string Description { get; }
    public string HelpBadgeText { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (!SetProperty(ref _isChecked, value)) return;
            _onChanged();
        }
    }

    public OptionCheckboxItemViewModel(string name, string label, string description, bool isChecked, Action onChanged, bool showHelp = false)
    {
        Name = name;
        Label = OptionFieldViewModel.SanitizeDisplayText(label);
        Description = OptionFieldViewModel.SanitizeDisplayText(description);
        HelpBadgeText = showHelp ? Description : "";
        _isChecked = isChecked;
        _onChanged = onChanged;
    }
}

public sealed class OptionInputItemViewModel : ObservableObject
{
    private string _text;
    private string _validationError = "";
    private readonly Action<string, string> _onChanged;

    public string Name { get; }
    public string Label { get; }
    public string DisplayLabel { get; }
    public string Placeholder { get; }
    public string Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string HelpBadgeText { get; }
    public bool ShowLabel { get; }
    public string PipelineType { get; }
    public string? VerifyPattern { get; }
    public bool IsPresetFileInput { get; }
    public ObservableCollection<string> PresetChoices { get; } = [];
    private readonly InterfaceInputField _spec;

    public string Text
    {
        get => _text;
        set
        {
            var v = value ?? "";
            if (!SetProperty(ref _text, v)) return;
            Validate();
            _onChanged(Name, v);
        }
    }

    public string ValidationError
    {
        get => _validationError;
        private set
        {
            if (SetProperty(ref _validationError, value))
                OnPropertyChanged(nameof(HasValidationError));
        }
    }

    public bool HasValidationError => !string.IsNullOrEmpty(_validationError);

    public OptionInputItemViewModel(
        InterfaceInputField spec,
        string initialValue,
        Action<string, string> onChanged,
        bool showLabel = true,
        bool showHelp = false,
        IReadOnlyList<string>? presetChoices = null)
    {
        _spec = spec;
        Name = spec.Name;
        Label = OptionFieldViewModel.SanitizeDisplayText(spec.Label);
        DisplayLabel = ResolveDisplayLabel(spec.Name, Label);
        Description = OptionFieldViewModel.SanitizeDisplayText(spec.Description);
        Placeholder = ResolvePlaceholder(spec, DisplayLabel);
        ShowLabel = showLabel;
        HelpBadgeText = showHelp ? Description : "";
        PipelineType = spec.PipelineType;
        VerifyPattern = spec.Verify;
        IsPresetFileInput = string.Equals(spec.Verify, ".+\\.json$", StringComparison.Ordinal) ||
                            spec.Name is "全部文件名" or "助战文件名" or "编队文件名" or "战斗列表文件名";
        if (IsPresetFileInput && presetChoices is not null)
            RefreshPresetChoices(presetChoices);
        _text = initialValue;
        _onChanged = onChanged;
        Validate();
    }

    private static string ResolveDisplayLabel(string name, string label)
    {
        if (name == "兑换物种类") return "兑换物 / 副本关键词";
        if (name is "难度" or "难度关键词" or "地城难度") return "难度关键词";
        if (name is "关卡名称关键词" or "自定义关卡") return "关卡名称关键词";
        if (name == "输入队伍ID") return "队伍编号";

        var trimmed = (label ?? "").Trim();
        var parenIdx = trimmed.IndexOfAny(['(', '（']);
        if (parenIdx > 0)
        {
            var head = trimmed[..parenIdx].Trim();
            if (!string.IsNullOrEmpty(head))
                return head;
        }
        return trimmed;
    }

    private static string ResolvePlaceholder(InterfaceInputField spec, string displayLabel)
    {
        return spec.Name switch
        {
            "兑换物种类" => "输入副本或兑换物关键词",
            "关卡名称关键词" or "自定义关卡" => "输入副本或关卡名称关键词",
            "难度" => "输入难度关键词（单难度填副本名）",
            "难度关键词" or "地城难度" => "输入难度关键词（勿填纯数字）",
            "输入队伍ID" or "team" => "留空沿用当前队伍 (1-15)",
            "挑战次数" => "如 999（>= 2 启用连战）",
            "目标补充体力" => "0 表示不使用（如 200）",
            "DP" => "0 表示不使用",
            "combat" => "留空使用官方自动作战",
            "全部文件名" or "助战文件名" or "编队文件名" or "战斗列表文件名" => "选择或输入 .json 文件名",
            _ when string.Equals(spec.PipelineType, "int", StringComparison.OrdinalIgnoreCase) =>
                string.IsNullOrWhiteSpace(spec.Default) ? "留空不限" : spec.Default,
            _ => string.IsNullOrWhiteSpace(displayLabel) ? "" : $"输入{displayLabel}"
        };
    }

    public void RefreshPresetChoices(IReadOnlyList<string> fileNames)
    {
        PresetChoices.Clear();
        PresetChoices.Add("");
        foreach (var f in fileNames)
        {
            if (!string.IsNullOrWhiteSpace(f) && !PresetChoices.Contains(f))
                PresetChoices.Add(f);
        }
    }

    private void Validate()
    {
        ValidationError = OptionCompiler.IsInputValueValid(_spec, _text)
            ? ""
            : $"格式需匹配：{VerifyPattern}";
    }
}

/// <summary>
/// Schema-driven form field VM for a single InterfaceOptionConfig.
/// Crucial stability rule: changing SelectedCase NEVER clears the parent ObservableCollection synchronously;
/// instead it notifies the host to schedule an in-place diff update via UI DispatcherPriority.Normal.
/// </summary>
public sealed class OptionFieldViewModel : ObservableObject
{
    private readonly OptionValue _backingValue;
    private readonly Action _onValueChanged;
    private readonly Action _onStructureChanged;
    private string? _selectedCase;
    private bool _switchChecked;
    private string _showDisplayText = "";

    private static readonly HashSet<string> HelpOptionKeys = new(StringComparer.Ordinal)
    {
        "play_times",
        "use_AP_potion",
        "use_DP_potion",
        "force_open_support",
        "claim_event_missions",
        "custom_stage_dungeon",
        "custom_stage_AP",
        "custom_stage_Activity",
        "select_team",
        "select_support_fast",
        "select_support",
        "select_formation",
        "select_combat_list",
        "select_json",
        "select_json_support",
        "select_support_notlist",
        "A",
        "B",
        "json_load",
    };

    private static readonly HashSet<string> HelpSubInputKeys = new(StringComparer.Ordinal)
    {
        "自定义关卡",
        "关卡名称关键词",
        "难度关键词",
        "地城难度",
        "兑换物种类",
        "难度",
        "全部文件名",
        "助战文件名",
        "编队文件名",
        "战斗列表文件名",
        "输入队伍ID",
    };

    internal static string SanitizeDisplayText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        return text.Contains('\u00B7') ? text.Replace("\u00B7", " - ") : text;
    }

    public InterfaceOptionConfig Spec { get; }
    public string OptionName => Spec.Name;
    public string Label => SanitizeDisplayText(Spec.Label);
    public string Description => SanitizeDisplayText(Spec.Description);
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string HelpBadgeText => HelpOptionKeys.Contains(OptionName) ? Description : "";
    public bool ShowCheckboxHeader => CheckboxItems.Count != 1 || !string.Equals(CheckboxItems[0].Label, Label, StringComparison.Ordinal);
    public string OptionType => Spec.Type;
    public int IndentLevel { get; private set; }
    public bool IsNested => IndentLevel > 0;
    public Thickness IndentMargin => IsNested ? new Thickness(0, 2, 0, 10) : new Thickness(0, 0, 0, 10);
    public bool IsAdvanced { get; }

    public IReadOnlyList<InterfaceOptionCase> Cases => Spec.Cases;
    public IReadOnlyList<NamedOption> DisplayCases { get; }
    public ObservableCollection<OptionCheckboxItemViewModel> CheckboxItems { get; } = [];
    public ObservableCollection<OptionInputItemViewModel> InputItems { get; } = [];

    public bool IsSelect => Spec.Type == "select";
    public bool IsSwitch => Spec.Type == "switch";
    public bool IsCheckbox => Spec.Type == "checkbox";
    public bool IsInput => Spec.Type == "input";
    public bool IsShow => Spec.Type == "show";

    public bool IsCompactNumericGrid =>
        IsInput &&
        InputItems.Count is >= 2 and <= 4 &&
        InputItems.All(i => !i.IsPresetFileInput && string.Equals(i.PipelineType, "int", StringComparison.OrdinalIgnoreCase));

    public int CompactGridColumns => InputItems.Count == 3 ? 3 : 2;

    public OptionFieldViewModel(
        InterfaceOptionConfig spec,
        OptionValue backingValue,
        int indentLevel,
        bool isAdvanced,
        string stateFilePath,
        Action onValueChanged,
        Action onStructureChanged,
        IReadOnlyList<string>? presetChoices = null)
    {
        Spec = spec;
        _backingValue = backingValue;
        IndentLevel = indentLevel;
        IsAdvanced = isAdvanced;
        _onValueChanged = onValueChanged;
        _onStructureChanged = onStructureChanged;
        DisplayCases = spec.Cases
            .Select(c => new NamedOption(c.Name, SanitizeDisplayText(c.Label)))
            .ToList();

        if (IsSelect || IsSwitch)
        {
            _selectedCase = OptionCompiler.ResolveSelectedCaseName(spec, backingValue);
            _switchChecked = string.Equals(_selectedCase, "Yes", StringComparison.OrdinalIgnoreCase);
        }
        else if (IsCheckbox)
        {
            var selected = OptionCompiler.ResolveSelectedCheckboxCases(spec, backingValue);
            foreach (var c in spec.Cases)
            {
                CheckboxItems.Add(new OptionCheckboxItemViewModel(
                    c.Name, c.Label, c.Description, selected.Contains(c.Name), OnCheckboxToggled));
            }
        }
        else if (IsInput)
        {
            var singleSameLabel = spec.Inputs.Count == 1 &&
                                  (string.Equals(spec.Inputs[0].Label, spec.Label, StringComparison.Ordinal) ||
                                   string.Equals(spec.Name, "select_team", StringComparison.Ordinal));
            foreach (var inp in spec.Inputs)
            {
                var init = inp.Default;
                if (backingValue.Inputs is not null && backingValue.Inputs.TryGetValue(inp.Name, out var saved))
                    init = saved ?? "";
                InputItems.Add(new OptionInputItemViewModel(
                    inp,
                    init,
                    OnInputUpdated,
                    showLabel: !singleSameLabel,
                    showHelp: !singleSameLabel && HelpSubInputKeys.Contains(inp.Name),
                    presetChoices: presetChoices));
            }
        }
        else if (IsShow)
        {
            RefreshShowData(stateFilePath);
        }
    }

    public void RefreshPresetChoices(IReadOnlyList<string> fileNames)
    {
        foreach (var inp in InputItems)
        {
            if (inp.IsPresetFileInput)
                inp.RefreshPresetChoices(fileNames);
        }
    }

    public void UpdateIndent(int indentLevel)
    {
        if (IndentLevel == indentLevel) return;
        IndentLevel = indentLevel;
        OnPropertyChanged(nameof(IndentLevel));
        OnPropertyChanged(nameof(IsNested));
        OnPropertyChanged(nameof(IndentMargin));
    }

    public string? SelectedCase
    {
        get => _selectedCase;
        set
        {
            if (string.Equals(_selectedCase, value, StringComparison.Ordinal)) return;
            _selectedCase = value;
            _backingValue.Value = value;
            OnPropertyChanged(nameof(SelectedCase));

            if (IsSwitch)
            {
                var nextBool = string.Equals(value, "Yes", StringComparison.OrdinalIgnoreCase);
                if (_switchChecked != nextBool)
                {
                    _switchChecked = nextBool;
                    OnPropertyChanged(nameof(SwitchChecked));
                }
            }

            _onValueChanged();
            _onStructureChanged();
        }
    }

    public bool SwitchChecked
    {
        get => _switchChecked;
        set
        {
            if (_switchChecked == value) return;
            _switchChecked = value;
            OnPropertyChanged(nameof(SwitchChecked));
            SelectedCase = value ? "Yes" : "No";
        }
    }

    public string ShowDisplayText
    {
        get => _showDisplayText;
        private set => SetProperty(ref _showDisplayText, value);
    }

    public void RefreshShowData(string stateFilePath)
    {
        if (!IsShow || Spec.Shows.Count == 0)
        {
            ShowDisplayText = "";
            return;
        }

        var lines = new List<string>();
        foreach (var sh in Spec.Shows)
        {
            var node = OptionCompiler.ReadShowState(stateFilePath, sh.JsonPath);
            if (node is null)
            {
                lines.Add($"{sh.Label}：暂无记录（运行一次「检查任务进度」后更新）");
            }
            else if (node is JsonObject obj)
            {
                foreach (var (k, v) in obj)
                {
                    if (v is JsonObject detail)
                    {
                        var cur = detail["current"]?.ToString() ?? "0";
                        var tgt = detail["target"]?.ToString() ?? "?";
                        var done = detail["completed"]?.GetValue<bool>() == true ? "[已完成]" : "[未完成]";
                        lines.Add($"{done} {k}：{cur} / {tgt}");
                    }
                    else
                    {
                        lines.Add($"{k}：{v}");
                    }
                }
            }
            else
            {
                lines.Add($"{sh.Label}：{node}");
            }
        }

        ShowDisplayText = string.Join("\n", lines);
    }

    private void OnCheckboxToggled()
    {
        _backingValue.SelectedCases = CheckboxItems.Where(i => i.IsChecked).Select(i => i.Name).ToList();
        _onValueChanged();
        _onStructureChanged();
    }

    private void OnInputUpdated(string fieldName, string value)
    {
        _backingValue.Inputs ??= new Dictionary<string, string>(StringComparer.Ordinal);
        _backingValue.Inputs[fieldName] = value;
        _onValueChanged();
    }
}
