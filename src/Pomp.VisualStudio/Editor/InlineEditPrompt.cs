using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Composition;
using Pomp.VisualStudio.Interop;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>What the POMP prompt at the selection does with the text.</summary>
    internal enum PromptAction
    {
        /// <summary>A chat message about the selection, sent at once.</summary>
        Ask,

        /// <summary>The text goes into the chat input, to be continued there.</summary>
        ToChatInput,
    }

    internal sealed class PromptResult
    {
        public PromptResult(string text, PromptAction action, IReadOnlyList<ScopeItem> items, string? editorSnapshot,
            PromptAgentOption? agent, PromptSessionOption? session)
        {
            Text = text; Action = action; Items = items; EditorSnapshot = editorSnapshot;
            AgentKind = agent?.Kind; AgentId = agent?.Id; SessionId = session?.SessionId; StartNewSession = session?.IsNew == true;
        }

        public string? EditorSnapshot { get; }
        public string? AgentKind { get; }
        public string? AgentId { get; }
        public string? SessionId { get; }
        public bool StartNewSession { get; }

        public IReadOnlyList<ScopeItem> Items { get; }

        public string Text { get; }

        public PromptAction Action { get; }
    }

    /// <summary>
    /// The POMP question prompt at the selection or the caret (Pomp.InlineEdit).
    /// Enter asks in chat, Shift+Enter moves the text into the chat input, Esc cancels; Enter while
    /// an IME composes is the IME's. It is a small modal VS dialog next to the selection, not a popup over the editor: while a text
    /// view is the active pane, Visual Studio turns Enter, Escape, Backspace, Tab and the arrows into editor commands before a popup's
    /// text box sees them (Enter replaced the selection with a line break). A modal dialog suspends that. It is drawn in the current VS
    /// theme's colors: a separate window does not see the shell's theme resources (a resource reference stayed white in the dark theme),
    /// so the colors are read once from VSColorTheme. The dialog frame VS adds to a DialogWindow (WS_EX_DLGMODALFRAME, a thick light
    /// frame drawn by DWM that ignores the theme) is removed once the window exists; only the 1 px themed border remains.
    /// </summary>
    internal sealed class InlineEditPrompt : DialogWindow
    {
        private static readonly Geometry AgentIcon = FrozenGeometry("M20,21 V19 A4,4 0 0 0 16,15 H8 A4,4 0 0 0 4,19 V21 M12,3 A4,4 0 1 0 12,11 A4,4 0 1 0 12,3");
        private static readonly Geometry TeamIcon = FrozenGeometry("M17,21 V19 A4,4 0 0 0 13,15 H5 A4,4 0 0 0 1,19 V21 M9,3 A4,4 0 1 0 9,11 A4,4 0 1 0 9,3 M23,21 V19 A4,4 0 0 0 20,15.13 M16,3.13 A4,4 0 0 1 16,10.88");

        private static Geometry FrozenGeometry(string data)
        {
            var geometry = Geometry.Parse(data);
            geometry.Freeze();
            return geometry;
        }

        private PromptResult? result;

        private InlineEditPrompt(PromptTargetCatalog catalog, IReadOnlyList<ScopeItem> items,
            Func<CancellationToken, Task<string>>? captureSnapshot)
        {
            Title = PompLanguage.Pick("POMP에게 질문", "Ask POMP");
            WindowStyle = WindowStyle.None;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            HasMaximizeButton = false;
            HasMinimizeButton = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Background = Themed(EnvironmentColors.ToolWindowBackgroundColorKey);
            Foreground = Themed(EnvironmentColors.ToolWindowTextColorKey);
            BorderBrush = Themed(EnvironmentColors.ToolWindowBorderColorKey);
            BorderThickness = new Thickness(1);

            var title = new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 6, 8, 0) };
            var input = new TextBox
            {
                MinWidth = 420, MaxWidth = 600, MaxLength = 2000, Margin = new Thickness(8, 6, 8, 4), Padding = new Thickness(3, 2, 3, 2),
                TextWrapping = TextWrapping.Wrap, AcceptsReturn = false,
                Background = Themed(CommonControlsColors.TextBoxBackgroundColorKey), Foreground = Themed(CommonControlsColors.TextBoxTextColorKey),
                CaretBrush = Themed(CommonControlsColors.TextBoxTextColorKey), BorderBrush = Themed(CommonControlsColors.TextBoxBorderFocusedColorKey),
                SelectionBrush = Themed(CommonControlsColors.ButtonBorderFocusedColorKey),
            };
            AutomationProperties.SetName(input, Title);
            var comboStyle = ComboBoxStyle();
            ComboBox Choice(string name)
            {
                var box = new ComboBox { Style = comboStyle };
                AutomationProperties.SetName(box, name);
                box.SetBinding(ToolTipProperty, new Binding("SelectedItem.Title")
                    { RelativeSource = RelativeSource.Self, TargetNullValue = name, FallbackValue = name });
                TextSearch.SetTextPath(box, nameof(PromptAgentOption.Title));
                return box;
            }
            var agents = Choice(PompLanguage.Pick("에이전트", "Agent"));
            agents.ItemTemplate = AgentItemTemplate();
            var sessions = Choice(PompLanguage.Pick("채팅 세션", "Chat session"));
            var row = new Grid { Margin = new Thickness(8, 6, 8, 0), Background = Brushes.Transparent };
            // The input sizes the dialog, not the longest conversation title.
            row.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = input });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64, GridUnitType.Star) });
            Grid.SetColumn(sessions, 2);
            row.Children.Add(agents);
            row.Children.Add(sessions);

            agents.SelectionChanged += (_, __) =>
            {
                if (agents.SelectedItem is not PromptAgentOption agent ||
                    !catalog.SessionsByAgentKey.TryGetValue(PromptTargetCatalog.AgentKey(agent.Kind, agent.Id), out var options))
                {
                    sessions.ItemsSource = null;
                    return;
                }
                sessions.ItemsSource = options;
                sessions.SelectedItem = options.FirstOrDefault(s => !s.IsNew && s.SessionId != null && s.SessionId == catalog.ActiveSessionId)
                    ?? options.FirstOrDefault(s => s.IsCurrent && !s.IsNew)
                    ?? options.FirstOrDefault(s => s.IsOpen && !s.IsNew)
                    ?? options.FirstOrDefault();
            };
            agents.ItemsSource = catalog.Agents;
            agents.SelectedItem = catalog.Agents.FirstOrDefault(a => PromptTargetCatalog.AgentKey(a.Kind, a.Id) == catalog.ActiveAgentKey)
                ?? catalog.Agents.FirstOrDefault();
            agents.DropDownClosed += (_, __) => input.Focus();
            sessions.DropDownClosed += (_, __) => input.Focus();
            CancellationTokenSource? pending = null;
            var style = ButtonStyle();
            var buttons = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 4, 8), MaxWidth = 600 };
            Button AddButton(string label, string keys, int minWidth = 96)
            {
                var button = new Button { Content = label, MinWidth = minWidth, Margin = new Thickness(0, 0, 6, 4), Style = style };
                // The key goes to screen readers only; the dialog shows no shortcut text.
                AutomationProperties.SetAcceleratorKey(button, keys);
                buttons.Children.Add(button);
                return button;
            }

            var ask = AddButton(PompLanguage.Pick("채팅으로 질문", "Ask in chat"), "Enter");
            ask.Tag = "primary";
            var draft = AddButton(PompLanguage.Pick("채팅 입력창으로", "Move to chat input"), "Shift+Enter");
            var cancel = AddButton(PompLanguage.Pick("취소", "Cancel"), "Esc", minWidth: 72);
            cancel.IsCancel = true;

            var panel = new StackPanel { Background = Brushes.Transparent };
            panel.Children.Add(title);
            panel.Children.Add(row);
            ask.Click += (_, __) => Choose(PromptAction.Ask);
            draft.Click += (_, __) => Choose(PromptAction.ToChatInput);
            PreviewKeyDown += (_, e) =>
            {
                // Enter while an IME composes arrives as ImeProcessed and is left to the IME.
                if (e.Key != Key.Enter || Keyboard.FocusedElement != input) return;
                e.Handled = true;
                switch (Keyboard.Modifiers)
                {
                    case ModifierKeys.None: Choose(PromptAction.Ask); break;
                    case ModifierKeys.Shift: Choose(PromptAction.ToChatInput); break;
                }
            };
            Closed += (_, __) => pending?.Cancel();
            panel.Children.Add(input);
            panel.Children.Add(buttons);
            Content = panel;
            Loaded += (_, __) => { input.Focus(); Keyboard.Focus(input); };
            // A borderless window has no title bar to drag: the panel's empty parts move it.
            MouseLeftButtonDown += (_, e) =>
            {
                if (e.OriginalSource == panel || e.OriginalSource == row || e.OriginalSource == title) DragMove();
            };

            void Choose(PromptAction action) => ChooseAsync(action).Forget(
                (IPompLogger?)PompServices.Current?.Logger ?? NullPompLogger.Instance, "Capturing the editor question");

            async Task ChooseAsync(PromptAction action)
            {
                var text = input.Text.Trim();
                if (pending != null || text.Length == 0) { input.Focus(); return; }
                string? snapshot = null;
                try
                {
                    if (items.Count == 0 && captureSnapshot != null)
                    {
                        using var stop = new CancellationTokenSource();
                        pending = stop;
                        input.IsReadOnly = true;
                        agents.IsEnabled = sessions.IsEnabled = ask.IsEnabled = draft.IsEnabled = false;
                        try
                        {
                            snapshot = await captureSnapshot(stop.Token);
                            stop.Token.ThrowIfCancellationRequested();
                        }
                        finally
                        {
                            pending = null;
                            input.IsReadOnly = false;
                            agents.IsEnabled = sessions.IsEnabled = ask.IsEnabled = draft.IsEnabled = true;
                        }
                    }
                    PompSession.ValidateEditorQuestion(text, ScopeSpan.Expand(items), snapshot == null ? null :
                        new ComposerPrefillPayload { EditorSnapshot = snapshot, IncludeEditorContext = true });
                }
                catch (OperationCanceledException)
                {
                    if (IsVisible) title.Text = PompLanguage.Pick("질문 취소", "Question cancelled");
                    return;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.IO.IOException or
                    UnauthorizedAccessException or TimeoutException or NotSupportedException or COMException)
                {
                    title.Text = ex.Message;
                    input.Focus();
                    return;
                }
                result = new PromptResult(text, action, items, snapshot, agents.SelectedItem as PromptAgentOption, sessions.SelectedItem as PromptSessionOption);
                DialogResult = true;
            }
        }

        internal static PromptResult? AskExplorer(PromptTargetCatalog catalog, IReadOnlyList<ScopeItem> items,
            Func<CancellationToken, Task<string>>? captureSnapshot = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Anchor at the invocation rather than borrowing the last editor's caret.
            var cursor = System.Windows.Forms.Cursor.Position;
            return Ask(Keyboard.FocusedElement as Visual ?? Application.Current.MainWindow,
                new Point(cursor.X, cursor.Y), catalog, items, captureSnapshot);
        }

        /// <summary>Ask at a screen-pixel anchor; cancellation returns null.</summary>
        public static PromptResult? Ask(Visual surface, Point anchor, PromptTargetCatalog catalog,
            IReadOnlyList<ScopeItem> items, Func<CancellationToken, Task<string>>? captureSnapshot)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var prompt = new InlineEditPrompt(catalog, items, captureSnapshot);
            var transform = PresentationSource.FromVisual(surface)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var place = transform.Transform(anchor);
            // The Explorer can be docked on another monitor. Use the work area containing the invocation.
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)anchor.X, (int)anchor.Y));
            var work = screen.WorkingArea;
            var area = Rect.Transform(new Rect(work.X, work.Y, work.Width, work.Height), transform);
            prompt.Left = Math.Max(area.Left, Math.Min(place.X, area.Right - 640));
            prompt.Top = Math.Max(area.Top, Math.Min(place.Y + 4, area.Bottom - 200));
            return prompt.ShowModal() == true ? prompt.result : null;
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

        /// <summary>Removes the non-client dialog frame (see the class summary) and colors the 1 px border Windows 11 draws itself like the theme.</summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            RemoveDialogFrame(this);
        }

        internal static void RemoveDialogFrame(Window window)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
            const int WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000, WS_SYSMENU = 0x00080000;
            const int WS_EX_DLGMODALFRAME = 0x00000001, WS_EX_WINDOWEDGE = 0x00000100, WS_EX_CLIENTEDGE = 0x00000200, WS_EX_STATICEDGE = 0x00020000;
            const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_FRAMECHANGED = 0x0020;
            SetWindowLong(handle, GWL_STYLE, GetWindowLong(handle, GWL_STYLE) & ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU));
            SetWindowLong(handle, GWL_EXSTYLE, GetWindowLong(handle, GWL_EXSTYLE) & ~(WS_EX_DLGMODALFRAME | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE | WS_EX_STATICEDGE));
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_FRAMECHANGED);
            try
            {
                // DWMWA_BORDER_COLOR (Windows 11; older Windows returns an error, which is fine): a COLORREF, 0x00BBGGRR.
                var color = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBorderColorKey);
                var border = color.R | (color.G << 8) | (color.B << 16);
                DwmSetWindowAttribute(handle, 34, ref border, sizeof(int));
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
            }
        }

        internal static SolidColorBrush Themed(ThemeResourceKey key, ThemeResourceKey? fallback = null)
        {
            var color = VSColorTheme.GetThemedColor(key);
            if (color.A == 0 && fallback != null) color = VSColorTheme.GetThemedColor(fallback);
            var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
            brush.Freeze();
            return brush;
        }

        private static DataTemplate AgentItemTemplate()
        {
            var dock = new FrameworkElementFactory(typeof(DockPanel));
            dock.SetValue(DockPanel.LastChildFillProperty, true);

            var icon = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path), "icon");
            icon.SetValue(System.Windows.Shapes.Path.DataProperty, AgentIcon);
            icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding
            {
                Path = new PropertyPath(System.Windows.Documents.TextElement.ForegroundProperty),
                RelativeSource = RelativeSource.Self,
            });
            icon.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 1.9d);
            icon.SetValue(System.Windows.Shapes.Shape.StrokeStartLineCapProperty, PenLineCap.Round);
            icon.SetValue(System.Windows.Shapes.Shape.StrokeEndLineCapProperty, PenLineCap.Round);
            icon.SetValue(System.Windows.Shapes.Shape.StrokeLineJoinProperty, PenLineJoin.Round);

            var canvas = new FrameworkElementFactory(typeof(Canvas));
            canvas.SetValue(WidthProperty, 24d);
            canvas.SetValue(HeightProperty, 24d);
            canvas.AppendChild(icon);

            var box = new FrameworkElementFactory(typeof(Viewbox));
            box.SetValue(DockPanel.DockProperty, Dock.Left);
            box.SetValue(WidthProperty, 13d);
            box.SetValue(HeightProperty, 13d);
            box.SetValue(MarginProperty, new Thickness(0, 0, 5, 0));
            box.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            box.AppendChild(canvas);
            dock.AppendChild(box);

            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding(nameof(PromptAgentOption.Title)));
            label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            label.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            dock.AppendChild(label);

            var team = new DataTrigger { Binding = new Binding(nameof(PromptAgentOption.Kind)), Value = "team" };
            team.Setters.Add(new Setter(System.Windows.Shapes.Path.DataProperty, TeamIcon, "icon"));

            var template = new DataTemplate { VisualTree = dock };
            template.Triggers.Add(team);
            return template;
        }

        private static Style ComboBoxStyle()
        {
            var text = Themed(CommonControlsColors.ComboBoxTextColorKey, CommonControlsColors.TextBoxTextColorKey);
            var glyph = Themed(CommonControlsColors.ComboBoxGlyphColorKey);
            var listBackground = Themed(CommonControlsColors.ComboBoxListBackgroundColorKey, CommonControlsColors.TextBoxBackgroundColorKey);
            var face = new FrameworkElementFactory(typeof(Border), "face");
            face.SetValue(Border.BackgroundProperty, Themed(CommonControlsColors.ComboBoxBackgroundColorKey, CommonControlsColors.TextBoxBackgroundColorKey));
            face.SetValue(Border.BorderBrushProperty, Themed(CommonControlsColors.ComboBoxBorderColorKey, EnvironmentColors.ToolWindowBorderColorKey));
            face.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            var arrow = new FrameworkElementFactory(typeof(TextBlock));
            arrow.SetValue(TextBlock.TextProperty, "▾");
            arrow.SetValue(TextBlock.ForegroundProperty, glyph.Color.A == 0 ? text : glyph);
            arrow.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Right);
            arrow.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            arrow.SetValue(MarginProperty, new Thickness(0, 0, 6, 0));
            face.AppendChild(arrow);
            var button = new ControlTemplate(typeof(ToggleButton)) { VisualTree = face };
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Themed(CommonControlsColors.ComboBoxBackgroundHoverColorKey, CommonControlsColors.ButtonHoverColorKey), "face"));
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, Themed(CommonControlsColors.ComboBoxBorderHoverColorKey, EnvironmentColors.ToolWindowBorderColorKey), "face"));
            button.Triggers.Add(hover);

            var grid = new FrameworkElementFactory(typeof(Grid));
            var toggle = new FrameworkElementFactory(typeof(ToggleButton));
            toggle.SetValue(Control.TemplateProperty, button);
            toggle.SetValue(FocusableProperty, false);
            toggle.SetValue(ButtonBase.ClickModeProperty, ClickMode.Press);
            toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(ComboBox.IsDropDownOpen))
                { RelativeSource = RelativeSource.TemplatedParent, Mode = BindingMode.TwoWay });
            grid.AppendChild(toggle);

            var selection = new FrameworkElementFactory(typeof(ContentPresenter));
            selection.SetValue(IsHitTestVisibleProperty, false);
            selection.SetValue(ClipToBoundsProperty, true);
            selection.SetValue(MarginProperty, new Thickness(7, 4, 24, 4));
            selection.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            selection.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, text);
            selection.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemProperty));
            selection.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemTemplateProperty));
            grid.AppendChild(selection);

            var popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
            popup.SetValue(Popup.AllowsTransparencyProperty, true);
            popup.SetValue(FocusableProperty, false);
            popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
            popup.SetValue(MaxHeightProperty, 260d);
            popup.SetBinding(Popup.PlacementTargetProperty, new Binding { RelativeSource = RelativeSource.TemplatedParent });
            popup.SetValue(Popup.IsOpenProperty, new TemplateBindingExtension(ComboBox.IsDropDownOpenProperty));
            var list = new FrameworkElementFactory(typeof(Border));
            list.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { RelativeSource = RelativeSource.TemplatedParent });
            list.SetValue(MaxHeightProperty, 260d);
            list.SetValue(Border.BackgroundProperty, listBackground);
            list.SetValue(Border.BorderBrushProperty, Themed(CommonControlsColors.ComboBoxListBorderColorKey, EnvironmentColors.ToolWindowBorderColorKey));
            list.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
            scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter), "ItemsPresenter"));
            list.AppendChild(scroll);
            popup.AppendChild(list);
            grid.AppendChild(popup);

            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding(nameof(PromptAgentOption.Title)));
            label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            var style = new Style(typeof(ComboBox));
            style.Setters.Add(new Setter(Control.ForegroundProperty, text));
            style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ComboBox)) { VisualTree = grid }));
            style.Setters.Add(new Setter(ItemsControl.ItemTemplateProperty, new DataTemplate { VisualTree = label }));
            style.Setters.Add(new Setter(ItemsControl.ItemContainerStyleProperty, ComboBoxItemStyle(text, listBackground)));
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
            style.Triggers.Add(disabled);
            return style;
        }

        private static Style ComboBoxItemStyle(Brush text, Brush background)
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
            border.AppendChild(content);
            var style = new Style(typeof(ComboBoxItem));
            style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ComboBoxItem)) { VisualTree = border }));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 3, 6, 3)));
            style.Setters.Add(new Setter(Control.ForegroundProperty, text));
            style.Setters.Add(new Setter(Control.BackgroundProperty, background));
            style.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(PromptSessionOption.Title))));
            var hover = new Trigger { Property = ComboBoxItem.IsHighlightedProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, Themed(CommonControlsColors.ComboBoxListItemBackgroundHoverColorKey, CommonControlsColors.ButtonHoverColorKey)));
            hover.Setters.Add(new Setter(Control.ForegroundProperty, Themed(CommonControlsColors.ComboBoxListItemTextHoverColorKey, CommonControlsColors.ButtonTextColorKey)));
            style.Triggers.Add(hover);
            return style;
        }

        /// <summary>A flat button in the theme's colors (the default WPF button keeps its light hover look in a dark theme).</summary>
        internal static Style ButtonStyle(Thickness? padding = null)
        {
            var border = new FrameworkElementFactory(typeof(Border), "border");
            border.SetValue(Border.BackgroundProperty, Themed(CommonControlsColors.ButtonColorKey));
            border.SetValue(Border.BorderBrushProperty, Themed(CommonControlsColors.ButtonBorderColorKey));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            border.SetValue(Border.PaddingProperty, padding ?? new Thickness(10, 3, 10, 3));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var defaulted = new Trigger { Property = FrameworkElement.TagProperty, Value = "primary" };
            defaulted.Setters.Add(new Setter(Border.BorderBrushProperty, Themed(CommonControlsColors.ButtonBorderDefaultColorKey), "border"));
            template.Triggers.Add(defaulted);
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Themed(CommonControlsColors.ButtonHoverColorKey), "border"));
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, Themed(CommonControlsColors.ButtonBorderHoverColorKey), "border"));
            template.Triggers.Add(hover);
            var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(Border.BorderBrushProperty, Themed(CommonControlsColors.ButtonBorderFocusedColorKey), "border"));
            template.Triggers.Add(focused);
            var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty, Themed(CommonControlsColors.ButtonPressedColorKey), "border"));
            template.Triggers.Add(pressed);
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Themed(CommonControlsColors.ButtonTextColorKey)));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
            style.Triggers.Add(disabled);
            return style;
        }
    }
}
