using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Haa.Core.Formation;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Views.Controls;

public partial class CardPickerDialog : Window
{
    private const int ColumnsPerRow = 6;
    private static readonly SemaphoreSlim DecodeGate = new(4, 4);

    internal sealed class PickerTileItem : INotifyPropertyChanged
    {
        private readonly Action<PickerTileItem> _requestIconLoad;
        private ImageSource? _icon;
        private int _iconRequested;
        private bool _isSelected;

        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public string FullTooltip { get; init; } = "";
        public string SearchBlob { get; init; } = "";
        public string IconPath { get; init; } = "";
        public int Rarity { get; init; }
        public bool IsLowStar { get; init; }
        public string CategoryKey { get; init; } = "";
        public HashSet<string>? EffectKeys { get; init; }
        public object Payload { get; init; } = null!;

        public PickerTileItem(Action<PickerTileItem> requestIconLoad)
        {
            _requestIconLoad = requestIconLoad;
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }

        public ImageSource? Icon
        {
            get
            {
                if (_icon is not null)
                    return _icon;
                if (BitmapHelper.TryGetCachedIcon(IconPath, 96, out var cached))
                {
                    _icon = cached;
                    return _icon;
                }
                if (Interlocked.CompareExchange(ref _iconRequested, 1, 0) == 0)
                    _requestIconLoad(this);
                return null;
            }
        }

        public void SetLoadedIcon(ImageSource? bitmap)
        {
            _icon = bitmap;
            OnPropertyChanged(nameof(Icon));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    internal sealed class PickerTileRow
    {
        public IReadOnlyList<PickerTileItem> Items { get; init; } = [];
    }

    private readonly bool _isCharacterMode;
    private readonly List<PickerTileItem> _allItems;
    private readonly List<ToggleButton> _categoryButtons = [];
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly CancellationTokenSource _closeCts = new();
    private string _selectedCategory = "all_items";
    private PickerTileItem? _selectedTile;

    public bool WasCleared { get; private set; }
    public CharacterCardEntry? SelectedCharacter { get; private set; }
    public ArCardEntry? SelectedAr { get; private set; }

    private CardPickerDialog(bool isCharacterMode, string title, bool allowClear, List<PickerTileItem> items, List<(string Key, string Label)> chips)
    {
        InitializeComponent();
        _isCharacterMode = isCharacterMode;
        _allItems = items;
        Title = title;
        ClearButton.Visibility = allowClear ? Visibility.Visible : Visibility.Collapsed;

        _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(75),
        };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            ApplyFilter();
        };

        RarityFilterBox.ItemsSource = isCharacterMode
            ? new[] { "全部", "5★", "4★", "3★", "低星" }
            : new[] { "全部", "5★", "4★", "3★" };
        RarityFilterBox.SelectedIndex = 0;

        BuildChips(chips);
        ApplyFilter();

        Loaded += (_, _) => SearchBox.Focus();
        Closed += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            try { _closeCts.Cancel(); } catch { }
            _closeCts.Dispose();
        };
    }

    public static CardPickResult<CharacterCardEntry> ShowCharacterPicker(
        FormationCatalog catalog,
        string title,
        bool allowClear,
        Window? owner)
    {
        CardPickerDialog? dlg = null;
        void RequestIcon(PickerTileItem item) => dlg?.EnqueueIconLoad(item);

        var items = new List<PickerTileItem>(catalog.Characters.Count);
        foreach (var c in catalog.Characters)
        {
            if (string.IsNullOrEmpty(c.IconPath)) continue;
            items.Add(new PickerTileItem(RequestIcon)
            {
                Title = c.DisplayTitle,
                Subtitle = c.Subtitle,
                FullTooltip = $"{c.DisplayTitle}\n{c.Key} / {(c.IsLowStar ? c.LowStarElement : $"#{c.VariantId:D2}")}\n{c.Subtitle}",
                SearchBlob = c.SearchBlob,
                IconPath = c.IconPath,
                Rarity = c.Rarity,
                IsLowStar = c.IsLowStar,
                CategoryKey = c.Element,
                Payload = c,
            });
        }

        var chips = new List<(string Key, string Label)>
        {
            ("all_items", "全部"),
            ("fire", "火"), ("water", "水"), ("wood", "木"),
            ("light", "天"), ("dark", "冥"), ("evil", "魔"),
            ("hero", "英雄"), ("world", "世界"), ("all", "全"),
            ("zero", "零"), ("infinity", "无限"), ("god", "神"),
        };

        dlg = new CardPickerDialog(true, title, allowClear, items, chips) { Owner = owner };
        var ok = dlg.ShowDialog() == true;
        return new CardPickResult<CharacterCardEntry>(ok, dlg.WasCleared, dlg.SelectedCharacter);
    }

    public static CardPickResult<ArCardEntry> ShowArPicker(
        FormationCatalog catalog,
        string title,
        bool allowClear,
        Window? owner)
    {
        CardPickerDialog? dlg = null;
        void RequestIcon(PickerTileItem item) => dlg?.EnqueueIconLoad(item);

        var items = new List<PickerTileItem>(catalog.ArCards.Count);
        foreach (var a in catalog.ArCards)
        {
            if (string.IsNullOrEmpty(a.IconPath)) continue;
            items.Add(new PickerTileItem(RequestIcon)
            {
                Title = a.DisplayName,
                Subtitle = a.HasDropBoost ? $"{a.Rarity}★ / {a.EffectSummary}" : $"{a.Rarity}★ / {a.Id}",
                FullTooltip = a.HasDropBoost
                    ? $"{a.DisplayName}\n{a.Id} / {a.Rarity}★\n{a.EffectSummary}"
                    : $"{a.DisplayName}\n{a.Id} / {a.Rarity}★",
                SearchBlob = a.SearchBlob,
                IconPath = a.IconPath,
                Rarity = a.Rarity,
                EffectKeys = a.Effects.Count > 0 ? new HashSet<string>(a.Effects.Keys, StringComparer.OrdinalIgnoreCase) : null,
                Payload = a,
            });
        }

        var chips = new List<(string Key, string Label)>
        {
            ("all_items", "全部"),
            ("any_drop", "掉落加成"),
            ("coin", "金币"),
            ("flower", "花朵"),
            ("seed", "种子"),
            ("ar", "AR币"),
            ("point", "战友点"),
            ("character_exp", "角色经验"),
            ("user_exp", "玩家经验"),
            ("community_change", "工会装饰"),
            ("community_update", "工会强化"),
        };

        dlg = new CardPickerDialog(false, title, allowClear, items, chips) { Owner = owner };
        var ok = dlg.ShowDialog() == true;
        return new CardPickResult<ArCardEntry>(ok, dlg.WasCleared, dlg.SelectedAr);
    }

    private void EnqueueIconLoad(PickerTileItem item)
    {
        var token = _closeCts.Token;
        if (token.IsCancellationRequested) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await DecodeGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (token.IsCancellationRequested) return;
                    var bmp = BitmapHelper.LoadFrozenIcon(item.IconPath, 96);
                    if (bmp is not null && !token.IsCancellationRequested)
                    {
                        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        {
                            if (!_closeCts.IsCancellationRequested)
                                item.SetLoadedIcon(bmp);
                        });
                    }
                }
                finally
                {
                    DecodeGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void BuildChips(List<(string Key, string Label)> chips)
    {
        CategoryChipPanel.Children.Clear();
        _categoryButtons.Clear();
        var chipStyle = TryFindResource("HaaChipToggleStyle") as Style;

        foreach (var (key, label) in chips)
        {
            var btn = new ToggleButton
            {
                Content = label,
                Tag = key,
                IsChecked = key == "all_items",
                Margin = new Thickness(0, 0, 5, 4),
            };
            if (chipStyle is not null)
                btn.Style = chipStyle;
            btn.Click += OnChipClick;
            _categoryButtons.Add(btn);
            CategoryChipPanel.Children.Add(btn);
        }
    }

    private void OnChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;
        _selectedCategory = clicked.Tag?.ToString() ?? "all_items";
        foreach (var b in _categoryButtons)
            b.IsChecked = ReferenceEquals(b, clicked);
        _searchDebounceTimer.Stop();
        ApplyFilter();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (_allItems is null) return;
        var q = (SearchBox.Text ?? "").Trim().ToLowerInvariant();
        var tokens = q.Length == 0 ? [] : q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var raritySel = RarityFilterBox.SelectedItem?.ToString() ?? "全部";

        int targetRarity = -1;
        bool filterLowStar = raritySel == "低星";
        if (!filterLowStar && raritySel.EndsWith("★", StringComparison.Ordinal) && int.TryParse(raritySel[..^1], out var rNum))
            targetRarity = rNum;

        var rows = FilterAndChunk(_allItems, _isCharacterMode, _selectedCategory, filterLowStar, targetRarity, tokens, out var matchCount);

        // Preserve selection only if still visible
        if (_selectedTile is not null && !rows.Any(r => r.Items.Contains(_selectedTile)))
        {
            _selectedTile.IsSelected = false;
            _selectedTile = null;
            ConfirmButton.IsEnabled = false;
        }

        CardRowListBox.ItemsSource = rows;
        CountLabel.Text = $"{matchCount} 项";
    }

    internal static List<PickerTileRow> FilterAndChunk(
        List<PickerTileItem> allItems,
        bool isCharacterMode,
        string selectedCategory,
        bool filterLowStar,
        int targetRarity,
        string[] tokens,
        out int matchCount)
    {
        var matches = new List<PickerTileItem>(Math.Min(allItems.Count, 128));
        var checkCategory = selectedCategory != "all_items";
        var anyDrop = selectedCategory == "any_drop";

        for (int i = 0; i < allItems.Count; i++)
        {
            var item = allItems[i];
            if (checkCategory)
            {
                if (isCharacterMode)
                {
                    if (!string.Equals(item.CategoryKey, selectedCategory, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else if (anyDrop)
                {
                    if (item.EffectKeys is null || item.EffectKeys.Count == 0)
                        continue;
                }
                else
                {
                    if (item.EffectKeys is null || !item.EffectKeys.Contains(selectedCategory))
                        continue;
                }
            }

            if (filterLowStar)
            {
                if (!item.IsLowStar && item.Rarity > 2)
                    continue;
            }
            else if (targetRarity > 0 && item.Rarity != targetRarity)
            {
                continue;
            }

            if (tokens.Length > 0)
            {
                var blob = item.SearchBlob;
                var allMatched = true;
                for (int t = 0; t < tokens.Length; t++)
                {
                    if (blob.IndexOf(tokens[t], StringComparison.Ordinal) < 0)
                    {
                        allMatched = false;
                        break;
                    }
                }
                if (!allMatched)
                    continue;
            }

            matches.Add(item);
        }

        matchCount = matches.Count;
        var rowCount = (matchCount + ColumnsPerRow - 1) / ColumnsPerRow;
        var rows = new List<PickerTileRow>(rowCount);
        for (int i = 0; i < matchCount; i += ColumnsPerRow)
        {
            var len = Math.Min(ColumnsPerRow, matchCount - i);
            var slice = new PickerTileItem[len];
            matches.CopyTo(i, slice, 0, len);
            rows.Add(new PickerTileRow { Items = slice });
        }
        return rows;
    }

    private void OnTileMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not PickerTileItem tile)
            return;

        if (!ReferenceEquals(_selectedTile, tile))
        {
            if (_selectedTile is not null)
                _selectedTile.IsSelected = false;
            _selectedTile = tile;
            _selectedTile.IsSelected = true;
            ConfirmButton.IsEnabled = true;
        }

        if (e.ClickCount >= 2)
            CommitSelection();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => CommitSelection();

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        WasCleared = true;
        SelectedCharacter = null;
        SelectedAr = null;
        DialogResult = true;
    }

    private void CommitSelection()
    {
        if (_selectedTile is null) return;
        if (_isCharacterMode)
            SelectedCharacter = _selectedTile.Payload as CharacterCardEntry;
        else
            SelectedAr = _selectedTile.Payload as ArCardEntry;
        DialogResult = true;
    }
}
