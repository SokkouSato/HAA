using Haa.Core.Config;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public sealed class PostActionViewModel : ObservableObject
{
    private readonly ConfigStore _configStore;
    private readonly IDialogService _dialogs;
    private HaaProfile _profile;

    public PostActionViewModel(ConfigStore configStore, IDialogService dialogs)
    {
        _configStore = configStore;
        _dialogs = dialogs;
        _profile = configStore.Current.GetActiveProfile();

        SetDoNothingCommand = new RelayCommand(SetDoNothing);
        BrowseProgramCommand = new RelayCommand(BrowseProgram);
    }

    public RelayCommand SetDoNothingCommand { get; }
    public RelayCommand BrowseProgramCommand { get; }

    public void BindProfile(HaaProfile profile)
    {
        _profile = profile;
        RaiseAll();
    }

    public bool IsDoNothing
    {
        get => PostActionPolicy.IsDoNothing(_profile.PostAction);
        set
        {
            if (value)
                SetDoNothing();
        }
    }

    public bool CloseController
    {
        get => _profile.PostAction.CloseController;
        set
        {
            if (_profile.PostAction.CloseController == value) return;
            _profile.PostAction.CloseController = value;
            NotifyAndSave();
        }
    }

    public bool RunProgram
    {
        get => _profile.PostAction.RunProgram;
        set
        {
            if (_profile.PostAction.RunProgram == value) return;
            _profile.PostAction.RunProgram = value;
            NotifyAndSave();
        }
    }

    public string ProgramPath
    {
        get => _profile.PostAction.ProgramPath;
        set
        {
            var v = value ?? "";
            if (_profile.PostAction.ProgramPath == v) return;
            _profile.PostAction.ProgramPath = v;
            OnPropertyChanged(nameof(ProgramPath));
            _configStore.ScheduleSave();
        }
    }

    public string ProgramArgs
    {
        get => _profile.PostAction.ProgramArgs;
        set
        {
            var v = value ?? "";
            if (_profile.PostAction.ProgramArgs == v) return;
            _profile.PostAction.ProgramArgs = v;
            OnPropertyChanged(nameof(ProgramArgs));
            _configStore.ScheduleSave();
        }
    }

    public PostActionExitMode ExitMode
    {
        get => _profile.PostAction.ExitMode;
        set
        {
            if (_profile.PostAction.ExitMode == value) return;
            PostActionPolicy.SetExitMode(_profile.PostAction, value);
            NotifyAndSave();
        }
    }

    public string OtherProfileId
    {
        get => _profile.PostAction.OtherProfileId;
        set
        {
            var v = value ?? "";
            if (_profile.PostAction.OtherProfileId == v) return;
            _profile.PostAction.OtherProfileId = v;
            OnPropertyChanged(nameof(OtherProfileId));
            _configStore.ScheduleSave();
        }
    }

    public bool SkipOnError
    {
        get => _profile.PostAction.SkipOnError;
        set
        {
            if (_profile.PostAction.SkipOnError == value) return;
            _profile.PostAction.SkipOnError = value;
            OnPropertyChanged(nameof(SkipOnError));
            _configStore.ScheduleSave();
        }
    }

    public string SummaryText
    {
        get
        {
            if (IsDoNothing) return "无动作";
            var parts = new List<string>();
            if (CloseController) parts.Add("关闭模拟器");
            if (RunProgram) parts.Add("运行程序");
            switch (ExitMode)
            {
                case PostActionExitMode.RunOther: parts.Add("切换配置"); break;
                case PostActionExitMode.CloseSoftware: parts.Add("关闭软件"); break;
                case PostActionExitMode.Shutdown: parts.Add("关机"); break;
            }
            return string.Join(" + ", parts);
        }
    }

    private void SetDoNothing()
    {
        PostActionPolicy.SetDoNothing(_profile.PostAction);
        NotifyAndSave();
    }

    private void BrowseProgram()
    {
        var picked = _dialogs.PickFile("选择完成后要运行的程序", "可执行文件 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(picked))
        {
            ProgramPath = picked;
            RunProgram = true;
        }
    }

    private void NotifyAndSave()
    {
        RaiseAll();
        _configStore.ScheduleSave();
    }

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(IsDoNothing));
        OnPropertyChanged(nameof(CloseController));
        OnPropertyChanged(nameof(RunProgram));
        OnPropertyChanged(nameof(ProgramPath));
        OnPropertyChanged(nameof(ProgramArgs));
        OnPropertyChanged(nameof(ExitMode));
        OnPropertyChanged(nameof(OtherProfileId));
        OnPropertyChanged(nameof(SkipOnError));
        OnPropertyChanged(nameof(SummaryText));
    }
}
