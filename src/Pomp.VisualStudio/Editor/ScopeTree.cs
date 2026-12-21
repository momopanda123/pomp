using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Pomp.Hosting;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>Keyboard focus belongs to the tree. Checked targets, including ones outside the current filter, are ordered separately.</summary>
    internal sealed class ScopeTree : TreeView
    {
        private readonly OrderedDictionary checks = new OrderedDictionary(StringComparer.Ordinal);
        private readonly Dictionary<string, Node> matches = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<string> collapsed = new HashSet<string>(StringComparer.Ordinal);
        private readonly Action changed;
        private readonly Action<ScopeItem> preview;
        private readonly Action<ScopeItem> activate;
        private readonly Action<ContextMenu, List<ScopeItem>> buildMenu;
        private List<Node> roots = new List<Node>();
        private Node? anchor;
        private List<ScopeItem>? selection;
        private IReadOnlyList<ScopeItem>? initial;

        internal ScopeTree(Action changed, Action<ScopeItem> preview, Action<ScopeItem> activate, Action<ContextMenu, List<ScopeItem>> buildMenu)
        {
            this.changed = changed;
            this.preview = preview;
            this.activate = activate;
            this.buildMenu = buildMenu;
            AutomationProperties.SetName(this, PompLanguage.Pick("작업 대상", "Work targets"));
            VirtualizingPanel.SetIsVirtualizing(this, true);
            VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
            ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
            ScrollViewer.SetCanContentScroll(this, true);
            ItemContainerStyle = new Style(typeof(TreeViewItem))
            {
                Setters =
                {
                    new Setter(TreeViewItem.IsExpandedProperty, new Binding(nameof(Node.Expanded)) { Mode = BindingMode.TwoWay }),
                    new Setter(AutomationProperties.NameProperty, new Binding(nameof(Node.Description))),
                    new Setter(ToolTipProperty, new Binding(nameof(Node.Description))),
                    new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                },
            };
            var row = new FrameworkElementFactory(typeof(DockPanel));
            var check = new FrameworkElementFactory(typeof(CheckBox));
            check.SetValue(FocusableProperty, false);
            check.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            check.SetValue(MarginProperty, new Thickness(2, 0, 5, 0));
            check.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(Node.Description)));
            check.SetBinding(VisibilityProperty, new Binding(nameof(Node.CheckVisibility)));
            check.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(Node.Checked)) { Mode = BindingMode.OneWay });
            row.AppendChild(check);
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            label.SetValue(MarginProperty, new Thickness(0, 2, 2, 2));
            label.SetBinding(TextBlock.TextProperty, new Binding(nameof(Node.Title)));
            label.SetBinding(TextBlock.FontWeightProperty, new Binding(nameof(Node.Weight)));
            row.AppendChild(label);
            ItemTemplate = new HierarchicalDataTemplate(typeof(Node))
            {
                VisualTree = row, ItemsSource = new Binding(nameof(Node.Children)), ItemContainerStyle = ItemContainerStyle,
            };
            ContextMenu = new ContextMenu();
            ContextMenuOpening += OpenMenu;
            AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnCheck));
            PreviewMouseLeftButtonDown += OnClick;
            PreviewKeyDown += OnKey;
            SelectedItemChanged += (_, e) =>
            {
                if (!IsKeyboardFocusWithin || !(e.NewValue is Node node) || !node.Matches) return;
                if (!Keyboard.IsKeyDown(Key.Up) && !Keyboard.IsKeyDown(Key.Down)) return;
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    anchor ??= e.OldValue as Node;
                    SelectNode(node, toggle: false, Keyboard.Modifiers);
                }
                else anchor = node;
            };
        }

        internal int ResultCount => matches.Count;
        internal int CheckCount => checks.Count;
        internal bool IsChecked(ScopeItem item) => checks.Contains(item.Key);
        internal List<ScopeItem> CheckedItems => selection ??= checks.Values.Cast<ScopeItem>().ToList();

        internal void Reset(IReadOnlyList<ScopeItem>? initial = null)
        {
            ContextMenu.IsOpen = false;
            selection = null;
            checks.Clear();
            collapsed.Clear();
            matches.Clear();
            ItemsSource = null;
            roots.Clear();
            anchor = null;
            this.initial = initial;
            if (initial == null) return;
            // Seed before the first async search. Typing or changing the filter may cancel that request.
            foreach (var item in initial)
            {
                var key = item.Key;
                if (!checks.Contains(key)) checks.Add(key, item);
            }
        }

        // A caret refresh can retain checks. A moved or edited declaration must not inherit a previous check at that position.
        internal void Reconcile(IReadOnlyList<ScopeItem> items, bool preserveMissing = false)
        {
            if (!preserveMissing) initial = null;
            if (checks.Count == 0) return;
            var retained = new Dictionary<string, ScopeItem>(StringComparer.Ordinal);
            var order = checks.Keys.Cast<string>().ToList();
            // An outline is complete for its document. A solution search is neither complete
            // nor authoritative for a checked target outside the current query.
            if (preserveMissing)
                foreach (var key in order) retained.Add(key, (ScopeItem)checks[key]!);
            Collect(items);
            selection = null;
            checks.Clear();
            foreach (var key in order)
            {
                if (retained.TryGetValue(key, out var item)) checks.Add(key, item);
            }

            void Collect(IReadOnlyList<ScopeItem> source)
            {
                foreach (var item in source)
                {
                    string key = item.Key;
                    if (checks[key] is ScopeItem old)
                    {
                        if ((preserveMissing || old.Label == item.Label) && old.Target.Range?.Fingerprint == item.Target.Range?.Fingerprint)
                            retained[key] = item;
                        else retained.Remove(key);
                    }
                    if (item.Children.Count > 0) Collect(item.Children);
                }
            }
        }

        internal void Display(IReadOnlyList<ScopeItem> items, string query, string? category, bool byName, bool showFile,
            bool filtered = false, ISet<string>? exclude = null)
        {
            ContextMenu.IsOpen = false;
            anchor = null;
            matches.Clear();
            var folded = category != null || query.Length != 0 ? new HashSet<string>(StringComparer.Ordinal) : collapsed;
            roots = Project(items);
            // A hierarchy can be partial; an empty solution query also need not enumerate symbols.
            // Keep every explicit original individually visible and removable outside the filters.
            if (initial != null && !filtered && category == null && query.Length == 0)
            {
                foreach (var item in initial)
                {
                    var key = item.Key;
                    if (matches.ContainsKey(key)) continue;
                    var row = new Node(item, key, true, showFile, null, folded) { Checked = checks.Contains(key) };
                    matches.Add(key, row);
                    roots.Add(row);
                }
            }
            ItemsSource = roots;
            changed();

            List<Node> Project(IReadOnlyList<ScopeItem> source)
            {
                var result = new List<Node>();
                Dictionary<string, Node>? names = null;
                foreach (var item in source)
                {
                    var key = item.Key;
                    if (exclude?.Contains(item.RelationKey) == true || matches.ContainsKey(key)) continue;
                    bool match = (category == null || item.Category == category) &&
                        (query.Length == 0 || item.Label.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                         (showFile && item.Target.FullPath.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
                    var children = item.Children.Count == 0 ? null : Project(item.Children);
                    if (!match && !(children?.Count > 0)) continue;
                    // A filtered-out parent keeps the hierarchy but is not an implicit select-all target.
                    var node = new Node(item, key, match && !matches.ContainsKey(key), showFile, children, folded);
                    if (node.Matches)
                    {
                        node.Checked = checks.Contains(key);
                        if (node.Checked && item.SemanticRelations != null && checks[key] is ScopeItem { SemanticRelations: null } old &&
                            old.Target.Range?.Fingerprint == item.Target.Range?.Fingerprint)
                        {
                            checks[key] = item;
                            selection = null;
                        }
                        matches.Add(key, node);
                    }
                    if (showFile || item.Target.Kind == "symbol")
                    {
                        names ??= new Dictionary<string, Node>(StringComparer.CurrentCultureIgnoreCase);
                        if (names.TryGetValue(item.Label, out var prior)) prior.Distinguish = node.Distinguish = true;
                        else names.Add(item.Label, node);
                    }
                    result.Add(node);
                }
                return byName ? result.OrderBy(n => n.Item.Label, StringComparer.CurrentCultureIgnoreCase).ToList() : result;
            }
        }

        internal void SelectResults()
        {
            foreach (var node in Enumerate(roots, expandedOnly: false)) SetCheck(node, true);
            changed();
        }

        internal void ClearChecks()
        {
            ClearSelectionSet();
            anchor = null;
            changed();
        }

        private void ClearSelectionSet()
        {
            foreach (string key in checks.Keys)
            {
                if (matches.TryGetValue(key, out var node)) node.Checked = false;
            }
            selection = null;
            checks.Clear();
        }

        private void SetCheck(Node node, bool value)
        {
            if (node.Checked == value) return;
            selection = null;
            if (value) checks.Add(node.Key, node.Item);
            else checks.Remove(node.Key);
            node.Checked = value;
        }

        private void SelectNode(Node node, bool toggle, ModifierKeys modifiers)
        {
            if ((modifiers & ModifierKeys.Shift) != 0 && anchor != null && node != anchor)
            {
                var visible = Enumerate(roots, expandedOnly: true).ToList();
                int start = visible.IndexOf(anchor), end = visible.IndexOf(node);
                if (start >= 0 && end >= 0)
                {
                    if ((modifiers & ModifierKeys.Control) == 0) ClearSelectionSet();
                    for (int i = start; ; i += start < end ? 1 : -1)
                    {
                        SetCheck(visible[i], true);
                        if (i == end) break;
                    }
                    changed();
                    return;
                }
            }
            if (!toggle) ClearSelectionSet();
            SetCheck(node, !node.Checked);
            anchor = node;
            changed();
        }

        private static IEnumerable<Node> Enumerate(IEnumerable<Node> nodes, bool expandedOnly)
        {
            foreach (var node in nodes)
            {
                if (node.Matches) yield return node;
                if (node.Children != null && (!expandedOnly || node.Expanded))
                {
                    foreach (var child in Enumerate(node.Children, expandedOnly)) yield return child;
                }
            }
        }

        private void OnCheck(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is CheckBox check) CheckRow(check, Keyboard.Modifiers);
        }

        internal void CheckRow(CheckBox check, ModifierKeys modifiers)
        {
            if (check.DataContext is not Node node) return;
            SelectNode(node, true, modifiers);
            // WPF toggles before Click. Extending an existing check need not raise PropertyChanged.
            if (check.IsChecked != node.Checked) check.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
        }

        private void OnClick(object sender, MouseButtonEventArgs e)
        {
            if (!(Row(e.OriginalSource, skipButtons: true) is TreeViewItem { Header: Node node } row) || !node.Matches) return;
            e.Handled = true;
            row.Focus();
            var modifiers = Keyboard.Modifiers;
            if (e.ClickCount == 2 && modifiers == ModifierKeys.None) { activate(node.Item); return; }
            SelectNode(node, (modifiers & ModifierKeys.Control) != 0, modifiers);
            if (modifiers == ModifierKeys.None) preview(node.Item);
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { SelectResults(); e.Handled = true; }
            if (!(SelectedItem is Node node) || !node.Matches) return;
            if (e.Key == Key.Space)
            {
                e.Handled = true;
                SelectNode(node, true, Keyboard.Modifiers);
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                activate(node.Item);
            }
        }

        private void OpenMenu(object sender, ContextMenuEventArgs e)
        {
            var row = Row(e.OriginalSource, skipButtons: false);
            var node = (e.CursorLeft < 0 ? SelectedItem : row?.Header) as Node;
            if (node == null || !node.Matches) { e.Handled = true; return; }
            row?.Focus();
            ContextMenu.Items.Clear();
            buildMenu(ContextMenu, node.Checked ? CheckedItems : new List<ScopeItem> { node.Item });
        }

        private TreeViewItem? Row(object source, bool skipButtons)
        {
            for (var element = source as DependencyObject; element != null && element != this;
                element = element is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(element))
            {
                if (element is TreeViewItem row) return row;
                if (skipButtons && element is ButtonBase) return null;
            }
            return null;
        }

        private sealed class Node : INotifyPropertyChanged
        {
            private readonly bool showFile;
            private readonly HashSet<string> collapsed;
            private bool isChecked;
            private string? description;

            internal Node(ScopeItem item, string key, bool matches, bool showFile, List<Node>? children, HashSet<string> collapsed)
            {
                Item = item;
                Key = key;
                Matches = matches;
                this.showFile = showFile;
                Children = children;
                this.collapsed = collapsed;
            }

            internal ScopeItem Item { get; }
            internal string Key { get; }
            internal bool Matches { get; }
            internal bool Distinguish { get; set; }
            public List<Node>? Children { get; }
            public Visibility CheckVisibility => Matches ? Visibility.Visible : Visibility.Hidden;
            public FontWeight Weight => Item.IsCurrent ? FontWeights.Bold : FontWeights.Normal;
            public bool Expanded
            {
                get => !collapsed.Contains(Key);
                set { if (value) collapsed.Remove(Key); else collapsed.Add(Key); }
            }
            public bool Checked
            {
                get => isChecked;
                internal set
                {
                    if (isChecked == value) return;
                    isChecked = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
                }
            }
            public event PropertyChangedEventHandler? PropertyChanged;

            public string Title
            {
                get
                {
                    var target = Item.Target;
                    var lines = string.Empty;
                    if (target.Range is { } range)
                    {
                        int first = range.StartLine + 1, last = Math.Max(first, range.EndLine + (range.EndColumn == 0 ? 0 : 1));
                        string span = first == last ? first.ToString() : first + "~" + last;
                        lines = "   " + (showFile ? System.IO.Path.GetFileName(target.FullPath) + ":" + span : PompLanguage.Pick(span + "행", "L" + span));
                    }
                    return (Item.IsEstimated ? PompLanguage.Pick("추정 · ", "Estimated · ") : "") +
                        (Distinguish ? ScopeSpan.DistinctLabel(Item) : Item.Label + lines);
                }
            }
            public string Description => description ??= string.Join(Environment.NewLine, new[]
            {
                Title, Item.IsCurrent ? PompLanguage.Pick("현재 위치", "Current location") : null, Item.Category,
                Item.Target.Range?.Label == Item.Label ? null : Item.Target.Range?.Label,
                Item.Target.FullPath, Item.Target.ProjectPath, Item.Detail,
            }.Where(text => !string.IsNullOrWhiteSpace(text)));
        }
    }
}
