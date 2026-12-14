using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ReadyDataBackup.ViewModels;

namespace ReadyDataBackup.Views;

/// <summary>
/// The Settings page: its cards scroll on the right, and beside them is a list of the cards that follows the scrolling
/// and goes to the one clicked, under a search box that finds a setting by its words, its description or its choices.
/// </summary>
public partial class SettingsView : UserControl
{
    /// <summary>
    /// The list beside the cards (with its margins), and the room the cards need beside it: narrower, the list and its
    /// search box make way.
    /// </summary>
    private const double IndexWidth = 252, CardsRoom = 640;

    /// <summary>How far into the page a section's title has to be scrolled to count as the one showing.</summary>
    private const double ShowingFrom = 24;

    private SettingsViewModel? _vm;
    private Window? _window;

    /// <summary>The page's sections, in order.</summary>
    private readonly List<Entry> _sections = new();

    /// <summary>
    /// The section last chosen in the list, and where that scrolled to: it stays chosen while the page is still
    /// there, even for a short section near the end that can't scroll up to the top.
    /// </summary>
    private Entry? _goal;
    private double _goalOffset;

    /// <summary>The list's selection is being set to follow the page, not chosen.</summary>
    private bool _syncing;

    private (AdornerLayer Layer, Adorner Adorner)? _flash;
    private Style? _sectionStyle, _labelStyle, _helpStyle;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) =>
        {
            BuildSections();
            ShowSections();
            FitIndex();
            _window = Window.GetWindow(this);
            if (_window != null) _window.PreviewKeyDown += Window_PreviewKeyDown;
            Attach();
            ShowUpdatesCard();
        };
        Unloaded += (_, _) =>
        {
            if (_window != null) _window.PreviewKeyDown -= Window_PreviewKeyDown;
            _window = null;
            Detach();
        };
        SizeChanged += (_, _) => FitIndex();
    }

    private void Attach()
    {
        var vm = DataContext as SettingsViewModel;
        if (ReferenceEquals(vm, _vm)) return;
        Detach();
        _vm = vm;
        if (_vm == null) return;
        _vm.PasswordsCleared += ClearPasswordBoxes;
        _vm.UpdatesCardRequested += ShowUpdatesCard;
    }

    private void Detach()
    {
        if (_vm == null) return;
        _vm.PasswordsCleared -= ClearPasswordBoxes;
        _vm.UpdatesCardRequested -= ShowUpdatesCard;
        _vm = null;
    }

    /// <summary>"See update", and the app opened again after an update: scroll the Updates card to the top.</summary>
    private void ShowUpdatesCard()
    {
        if (!IsLoaded || _vm == null || !_vm.TakeUpdatesCardRequest()) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!UpdatesSection.IsVisible) return;
            if (Searching) SearchBox.Clear();
            if (_sections.FirstOrDefault(s => s.Target == UpdatesSection) is { } updates) GoTo(updates);
        });
    }

    // PasswordBox.Password is deliberately not bindable; hand it to the view model directly.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.PendingPassword = Password.Password;
    }

    private void OnWebPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.PendingWebPassword = WebPassword.Password;
        _vm.PendingWebPassword2 = WebPassword2.Password;
    }

    // Copies one of the dashboard addresses; the button says "Copied" for a moment.
    private async void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url, Content: StackPanel content }) return;
        try { Clipboard.SetText(url); }
        catch (ExternalException)
        {
            if (_vm != null) _vm.Status = "Couldn't copy the address because another program is using the clipboard. Try again.";
            return;
        }
        var parts = content.Children.OfType<TextBlock>().ToList();
        if (parts.Count != 2) return;
        parts[0].Text = ""; // check mark
        parts[1].Text = "Copied";
        await Task.Delay(TimeSpan.FromSeconds(2));
        parts[0].Text = ""; // copy
        parts[1].Text = "Copy";
    }

    private void ClearPasswordBoxes()
    {
        Password.Clear();
        WebPassword.Clear();
        WebPassword2.Clear();
    }

    /// <summary>A line in the list: a section, or a setting the search found.</summary>
    public sealed class Entry
    {
        public Entry(string title, FrameworkElement target, FrameworkElement? flash = null)
        {
            Title = title;
            Target = target;
            FlashTarget = flash ?? target;
        }

        public string Title { get; }
        public string? Hint { get; init; }
        public string? Tip { get; init; }

        /// <summary>A setting the search found: going to it lights it up for a moment.</summary>
        public bool IsResult { get; init; }

        /// <summary>What the page scrolls to, and what lights up.</summary>
        public FrameworkElement Target { get; }
        public FrameworkElement FlashTarget { get; }
    }

    // ------------------------------------------------------------------ the list of sections

    private void BuildSections()
    {
        _sectionStyle = (Style)FindResource("CardTitle");
        _labelStyle = (Style)FindResource("FieldLabel");
        _helpStyle = (Style)FindResource("FieldHelp");
        // Once: the list holds these entries, and a page shown again keeps them
        if (_sections.Count > 0) return;
        foreach (var card in Cards.Children.OfType<Border>())
        {
            if (TitleOf(card) is { } title) _sections.Add(new Entry(title.Text, card));
        }
    }

    /// <summary>A card's title (the Updates card has its own inside it).</summary>
    private TextBlock? TitleOf(Border card) => Descendants(card).OfType<TextBlock>().FirstOrDefault(t => t.Style == _sectionStyle);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private void ShowSections()
    {
        _syncing = true;
        Index.ItemsSource = _sections;
        _syncing = false;
        AutomationProperties.SetName(Index, "Settings sections");
        NoResults.Visibility = Visibility.Collapsed;
        SyncIndex();
    }

    private bool Searching => SearchBox.Text.Trim().Length > 0;

    /// <summary>How far down the cards an element is.</summary>
    private double TopOf(FrameworkElement element) => element.TranslatePoint(new Point(0, 0), Cards).Y;

    private void PageScroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => SyncIndex();

    /// <summary>Chooses the section showing at the top of the page in the list (the last one, at the very end).</summary>
    private void SyncIndex()
    {
        if (Searching || _sections.Count == 0 || !IsLoaded) return;
        double offset = PageScroller.VerticalOffset;
        Entry current;
        if (_goal != null && Math.Abs(offset - _goalOffset) < 1) current = _goal;
        else
        {
            _goal = null;
            if (PageScroller.ScrollableHeight > 0 && offset >= PageScroller.ScrollableHeight - 1) current = _sections[^1];
            else
            {
                current = _sections[0];
                foreach (var entry in _sections)
                {
                    if (!entry.Target.IsVisible) continue;
                    if (TopOf(entry.Target) > offset + ShowingFrom) break;
                    current = entry;
                }
            }
        }
        if (Index.SelectedItem == current) return;
        _syncing = true;
        Index.SelectedItem = current;
        Index.ScrollIntoView(current);
        _syncing = false;
    }

    /// <summary>Narrow, the cards need the room: the list and its search box make way until it's wider again.</summary>
    private void FitIndex()
    {
        bool room = ActualWidth >= IndexWidth + CardsRoom;
        IndexPanel.Visibility = room ? Visibility.Visible : Visibility.Collapsed;
        IndexColumn.Width = new GridLength(room ? IndexWidth : 0);
        Cards.Margin = new Thickness(room ? 0 : 36, 4, 36, 36);
    }

    /// <summary>Scrolls the page to a section or a setting found; a setting found lights up for a moment.</summary>
    private void GoTo(Entry entry)
    {
        if (!entry.Target.IsVisible) return;
        PageScroller.UpdateLayout();
        bool heading = !entry.IsResult || entry.Target is Border;
        // A section goes to the top; a setting goes a little way down, with what's above it in view
        double offset = Math.Max(0, TopOf(entry.Target) - (heading ? 0 : 96));
        _goal = entry.IsResult ? null : entry;
        _goalOffset = Math.Min(offset, PageScroller.ScrollableHeight);
        PageScroller.ScrollToVerticalOffset(offset);
        if (entry.IsResult) Flash(entry.FlashTarget);
    }

    private void IndexItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: Entry entry }) GoTo(entry);
    }

    /// <summary>The arrow keys go through the list, and the page follows; a click goes there when the button comes up.</summary>
    private void Index_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Mouse.LeftButton == MouseButtonState.Pressed) return;
        if (Index.SelectedItem is Entry entry) GoTo(entry);
    }

    private void Index_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up && Index.SelectedIndex <= 0 && Searching)
        {
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Searching)
        {
            SearchBox.Clear();
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space && Index.SelectedItem is Entry entry)
        {
            GoTo(entry);
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------ search

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && IsVisible && IndexPanel.IsVisible)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when SearchBox.Text.Length > 0:
                SearchBox.Clear();
                e.Handled = true;
                break;
            case Key.Enter when Searching && Index.Items.Count > 0:
                GoTo((Entry)(Index.SelectedItem ?? Index.Items[0]));
                e.Handled = true;
                break;
            case Key.Down when Index.Items.Count > 0:
                // Into the list: the first setting found, or the section showing
                if (Searching || Index.SelectedIndex < 0) Index.SelectedIndex = 0;
                (Index.ItemContainerGenerator.ContainerFromIndex(Index.SelectedIndex) as ListBoxItem)?.Focus();
                e.Handled = true;
                break;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool typed = SearchBox.Text.Length > 0;
        SearchHint.Visibility = typed ? Visibility.Collapsed : Visibility.Visible;
        ClearSearch.Visibility = typed ? Visibility.Visible : Visibility.Collapsed;
        if (!Searching)
        {
            ShowSections();
            return;
        }
        var found = Find(SearchBox.Text);
        _syncing = true;
        Index.ItemsSource = found;
        Index.SelectedItem = null;
        _syncing = false;
        AutomationProperties.SetName(Index, "Settings found");
        NoResults.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private enum Kind { Title, Setting, Text }

    /// <summary>
    /// Something on the page the search can find: a card's title, a setting (a check box, a button, a list, or a
    /// field with its label above it), or a line of text (a description, or a status).
    /// </summary>
    private sealed class Findable
    {
        public required Kind Kind { get; init; }
        public required string Label { get; init; }
        public string? Path { get; init; }
        public required FrameworkElement Target { get; init; }
        public FrameworkElement? Flash { get; init; }
        public List<string> More { get; } = new();

        /// <summary>Text that isn't about a setting: its label only names its part of the page, like the path.</summary>
        public bool LabelIsPlace { get; init; }
    }

    /// <summary>
    /// Where the walk through a card is: its section, the part of it (the settings indented under a check box that
    /// turns them on), and the setting a description below would be about.
    /// </summary>
    private sealed class Walk
    {
        public required Border Card { get; init; }
        public required string Section { get; init; }
        public string? Part;
        public Findable? Last;
        public int Settings;
        public readonly List<Findable> Found = new();
        public string Path => Part == null ? Section : $"{Section} › {Part}";
    }

    /// <summary>Everything on the page the search can find, in order. Read afresh each time, since statuses change.</summary>
    private List<Findable> Findables()
    {
        var all = new List<Findable>();
        foreach (var card in Cards.Children.OfType<Border>())
        {
            if (!card.IsVisible || TitleOf(card) is not { } title) continue;
            var walk = new Walk { Card = card, Section = title.Text };
            Collect(card.Child, walk);
            all.AddRange(walk.Found);
        }
        return all;
    }

    private void Collect(object? node, Walk w)
    {
        switch (node)
        {
            case FrameworkElement { IsVisible: false }:
                return;
            case TextBlock t when t.Style == _sectionStyle:
                w.Part = null;
                w.Last = null;
                w.Found.Add(new Findable { Kind = Kind.Title, Label = t.Text, Target = w.Card, Flash = t });
                return;
            case CheckBox c:
                Add(w, new Findable { Kind = Kind.Setting, Label = TextOf(c.Content), Path = w.Path, Target = c }, c);
                return;
            case Button b:
                Add(w, new Findable { Kind = Kind.Setting, Label = LabelOf(b), Path = w.Path, Target = b }, b);
                return;
            case ComboBox list:
            {
                var found = new Findable { Kind = Kind.Setting, Label = AutomationProperties.GetName(list), Path = w.Path, Target = list };
                found.More.AddRange(ChoicesOf(list));
                Add(w, found, null);
                return;
            }
            case TextBlock t when IsGlyph(t):
                return;
            case TextBlock t:
            {
                // A description says more about the setting above it (it's a help line, or indented under it); other
                // text stands for its part of the page
                bool about = (t.Style == _helpStyle || t.Margin.Left > 0) && w.Last != null;
                foreach (var line in LinesOf(t))
                {
                    w.Found.Add(new Findable
                    {
                        Kind = Kind.Text, Label = about ? w.Last!.Label : w.Part ?? w.Section, Path = w.Path,
                        Target = about ? w.Last!.Target : t, More = { line }, LabelIsPlace = !about,
                    });
                }
                return;
            }
            case Panel p:
            {
                // Settings indented under a check box are its part of the card: "Notifications › E-mail"
                var outer = w.Part;
                if (p.Margin.Left > 0 && w.Last is { Target: CheckBox } owner) w.Part = owner.Label;
                if (FieldLabel(p) is { } label) CollectField(p, label, w);
                else
                {
                    foreach (var child in p.Children)
                    {
                        int before = w.Settings;
                        Collect(child, w);
                        // Help below a group of settings is about all of them, not the last one
                        if (child is Panel && w.Settings - before > 1) w.Last = null;
                    }
                }
                w.Part = outer;
                return;
            }
            case Decorator d:
                Collect(d.Child, w);
                return;
            case ContentControl { Content: var content }:
                Collect(content, w);
                return;
        }
    }

    /// <summary>
    /// A field: its label (above it, or before it on the same line) and what it holds, found by the label and by
    /// everything else in it (its help, its status, its list's choices, its buttons and the names they're read out by).
    /// </summary>
    private void CollectField(Panel field, TextBlock label, Walk w)
    {
        var found = new Findable { Kind = Kind.Setting, Label = label.Text, Path = w.Path, Target = field };
        foreach (var child in field.Children.OfType<object>().Skip(1)) Gather(child, found);
        Add(w, found, null);
    }

    private void Gather(object? node, Findable found)
    {
        switch (node)
        {
            case FrameworkElement { IsVisible: false }:
                return;
            case TextBlock t when IsGlyph(t):
                return;
            case TextBlock t:
                found.More.AddRange(LinesOf(t));
                return;
            case CheckBox c:
                found.More.Add(TextOf(c.Content));
                AddWords(found, c);
                return;
            case Button b:
                found.More.Add(LabelOf(b));
                AddWords(found, b);
                return;
            case ComboBox list:
                found.More.AddRange(ChoicesOf(list));
                AddWords(found, list);
                return;
            case ItemsControl items:
                // A list of addresses, say: its lines as they're shown
                found.More.AddRange(items.Items.OfType<string>());
                return;
            case Panel p:
                foreach (var child in p.Children) Gather(child, found);
                return;
            case Decorator d:
                Gather(d.Child, found);
                return;
            case FrameworkElement element:
                AddWords(found, element);
                return;
        }
    }

    private static void Add(Walk w, Findable found, FrameworkElement? words)
    {
        if (found.Label.Length == 0) return;
        if (words != null) AddWords(found, words);
        w.Found.Add(found);
        w.Last = found;
        w.Settings++;
    }

    /// <summary>A control's tooltip and spoken name, which can say more than its label.</summary>
    private static void AddWords(Findable found, FrameworkElement element)
    {
        if (element.ToolTip is string tip) found.More.Add(tip);
        var name = AutomationProperties.GetName(element);
        if (!string.IsNullOrEmpty(name) && name != found.Label) found.More.Add(name);
    }

    /// <summary>
    /// A field's label: a panel's first line, in the FieldLabel style above what it labels, or plain (no style of its
    /// own) on the same line before it.
    /// </summary>
    private TextBlock? FieldLabel(Panel panel)
    {
        if (panel.Children.Count < 2 || panel.Children[0] is not TextBlock { Text.Length: > 0 } label) return null;
        if (panel is StackPanel { Orientation: Orientation.Vertical } && label.Style == _labelStyle) return label;
        if (panel is StackPanel { Orientation: Orientation.Horizontal } && label.ReadLocalValue(StyleProperty) == DependencyProperty.UnsetValue
            && !IsGlyph(label))
            return label;
        return null;
    }

    /// <summary>A button's words, or for an icon alone, what it's read out as or its tooltip.</summary>
    private static string LabelOf(Button b)
    {
        var text = TextOf(b.Content);
        if (text.Length > 0) return text;
        var name = AutomationProperties.GetName(b);
        return !string.IsNullOrEmpty(name) ? name : b.ToolTip as string ?? "";
    }

    /// <summary>A list's choices as it shows them.</summary>
    private static IEnumerable<string> ChoicesOf(ComboBox list)
    {
        foreach (var item in list.Items)
        {
            string? text = item switch
            {
                string s => s,
                null => null,
                _ when !string.IsNullOrEmpty(list.DisplayMemberPath) => item.GetType().GetProperty(list.DisplayMemberPath)?.GetValue(item)?.ToString(),
                _ => item.ToString(),
            };
            if (!string.IsNullOrEmpty(text)) yield return text;
        }
    }

    /// <summary>An icon (a character of the icon font), which says nothing to search for.</summary>
    private static bool IsGlyph(TextBlock t) => t.Text.Length == 1 && t.Text[0] is >= '' and <= '';

    /// <summary>The words on a button or a check box: its text, or the texts in it (without its icon).</summary>
    private static string TextOf(object? content) => content switch
    {
        string s => s,
        TextBlock t => IsGlyph(t) ? "" : t.Text,
        Panel p => string.Join(" ", p.Children.OfType<TextBlock>().Where(t => !IsGlyph(t)).Select(t => t.Text)),
        _ => "",
    };

    /// <summary>A text block's lines, with its runs put together.</summary>
    private static IEnumerable<string> LinesOf(TextBlock t)
    {
        var text = new StringBuilder();
        if (t.Inlines.Count == 0) text.Append(t.Text);
        foreach (var inline in t.Inlines)
        {
            if (inline is LineBreak) text.Append('\n');
            else if (inline is Run run) text.Append(run.Text);
            else text.Append(new TextRange(inline.ContentStart, inline.ContentEnd).Text);
        }
        return text.ToString().Split('\n').Select(l => Regex.Replace(l, @"\s{2,}", " · ").Trim(' ', '·'))
            .Where(l => l.Length > 0);
    }

    /// <summary>
    /// The settings that have every word typed, the best first: card titles, then settings named by the words as
    /// typed, then by the words in any order, then by the words and their section; then the same again for words
    /// found inside longer words ("port" in "Export"); then settings found by the rest of their words (help, choices,
    /// tooltips), then other text. The section's name alone doesn't find a setting: the section is found. Hyphens
    /// don't count, so "email" finds "E-mail".
    /// </summary>
    private List<Entry> Find(string query)
    {
        var words = Plain(query).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string phrase = string.Join(' ', words);
        var ranked = new List<(int Rank, int Order, Entry Entry)>();
        var places = new HashSet<FrameworkElement>();
        int order = 0;
        foreach (var f in Findables())
        {
            order++;
            string label = f.LabelIsPlace ? "" : Plain(f.Label), path = Plain(f.Path ?? "");
            bool inLabel = words.All(label.Contains);
            int rank;
            string? said = null;
            switch (f.Kind)
            {
                case Kind.Title when inLabel:
                    rank = 0;
                    break;
                case Kind.Setting when label.Contains(phrase):
                    rank = 1;
                    break;
                case Kind.Setting when inLabel:
                    rank = 2;
                    break;
                case Kind.Setting when words.All(w => label.Contains(w) || path.Contains(w)) && words.Any(label.Contains):
                    rank = 3;
                    break;
                case Kind.Setting or Kind.Text:
                    // Every word somewhere in it, one at least in its own words; of its other words, the line with
                    // the most of the words looked for is said (the shortest of those)
                    string more = Plain(string.Join(' ', f.More));
                    if (!words.All(w => label.Contains(w) || path.Contains(w) || more.Contains(w))) continue;
                    if (!words.Any(w => label.Contains(w) || more.Contains(w))) continue;
                    var missing = words.Where(w => !label.Contains(w) && !path.Contains(w)).ToList();
                    // Text that only stands for its place on the page says its line, even when the place has the words
                    if (missing.Count == 0 && f.LabelIsPlace) missing = words.ToList();
                    if (missing.Count > 0)
                    {
                        said = f.More
                            .Select(m => (Text: m, Count: missing.Count(Plain(m).Contains)))
                            .Where(m => m.Count > 0)
                            .OrderByDescending(m => m.Count).ThenBy(m => m.Text.Length)
                            .Select(m => m.Text)
                            .FirstOrDefault();
                    }
                    rank = f.Kind == Kind.Setting ? 8 : 9;
                    break;
                default:
                    continue;
            }
            // Named by the words, but one of them only inside a longer word: after the settings named by them
            if (rank < 4 && !words.All(w => StartsWord(label, w) || StartsWord(path, w))) rank += 4;
            var entry = new Entry(f.Label, f.Target, f.Flash)
            {
                IsResult = true,
                Hint = f.Kind == Kind.Title
                    ? f.Path
                    : said == null ? f.Path : f.Kind == Kind.Setting && said.Length <= 40 ? $"{f.Path} · {said}" : Snippet(said, words),
                Tip = f.Label,
            };
            ranked.Add((rank, order, entry));
        }
        // One line for each place on the page, the best reason it was found
        var results = new List<Entry>();
        foreach (var (_, _, entry) in ranked.OrderBy(r => r.Rank).ThenBy(r => r.Order))
            if (places.Add(entry.FlashTarget) && results.Count < 60) results.Add(entry);
        return results;
    }

    /// <summary>Text to look in, or words looked for: lower case, without hyphens.</summary>
    private static string Plain(string text) => text.ToLowerInvariant().Replace("-", "").Replace("‑", "");

    /// <summary>A word looked for begins a word of the text (not only inside one).</summary>
    private static bool StartsWord(string text, string word)
    {
        for (int at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.Ordinal))
            if (at == 0 || !char.IsLetterOrDigit(text[at - 1])) return true;
        return false;
    }

    /// <summary>A few words of a long text around the first word looked for.</summary>
    private static string Snippet(string text, string[] words)
    {
        int at = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        int start = at <= 30 ? 0 : text.LastIndexOf(' ', at - 24) + 1;
        string part = text[start..];
        if (part.Length > 110)
        {
            int cut = part.LastIndexOf(' ', 110);
            part = part[..(cut > 40 ? cut : 110)] + "…";
        }
        return (start > 0 ? "…" : "") + part;
    }

    // ------------------------------------------------------------------ lighting up what the search went to

    private void Flash(FrameworkElement element)
    {
        if (_flash is { } old) old.Layer.Remove(old.Adorner);
        _flash = null;
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer == null) return;
        var accent = TryFindResource("AccentFillColorDefaultBrush") is SolidColorBrush brush ? brush.Color : Colors.DodgerBlue;
        var adorner = new FlashAdorner(element, accent) { Opacity = 0 };
        layer.Add(adorner);
        _flash = (layer, adorner);
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.15))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.3))));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.2)), new QuadraticEase()));
        fade.Completed += (_, _) =>
        {
            layer.Remove(adorner);
            if (_flash?.Adorner == adorner) _flash = null;
        };
        adorner.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>A rounded outline in the accent colour, faintly filled, around a setting.</summary>
    private sealed class FlashAdorner : Adorner
    {
        private readonly Pen _pen;
        private readonly Brush _fill;

        public FlashAdorner(UIElement element, Color accent) : base(element)
        {
            IsHitTestVisible = false;
            // Brushes of their own in the accent's colour: the theme's brush follows the theme, so it can't be frozen
            var line = new SolidColorBrush(accent);
            line.Freeze();
            _pen = new Pen(line, 2);
            _pen.Freeze();
            _fill = new SolidColorBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            _fill.Freeze();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var box = new Rect(AdornedElement.RenderSize);
            box.Inflate(8, 5);
            dc.DrawRoundedRectangle(_fill, _pen, box, 6, 6);
        }
    }
}
