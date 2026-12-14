using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Pomp.VisualStudio.Interop;

namespace Pomp.VisualStudio.Commands
{
    internal static class CodeReferenceMenu
    {
        internal static readonly (string Korean, string English) CopyLabel = ("POMP용 코드 참조 복사", "Copy Code Reference for POMP");
        internal static readonly (string Korean, string English) InsertLabel = ("POMP 입력창에 코드 참조 삽입", "Insert Code Reference into POMP Input");
        internal static readonly (string Korean, string English) CopyPathsLabel = ("POMP용 경로 참조 복사", "Copy Path Reference for POMP");
        internal static readonly (string Korean, string English) InsertPathsLabel = ("POMP 입력창에 경로 참조 삽입", "Insert Path Reference into POMP Input");
        private const double Gutter = 24, ButtonWidth = 32;
        private static ControlTemplate? copyIcon, insertIcon;
        private static bool installed;

        internal static void Install()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (installed) return;
            installed = true;
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(OnOpened));
        }

        private static void OnOpened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            // The shell binds automation names when it generates the item containers, after Opened.
            UiDispatch.Defer(DispatcherPriority.Loaded, "Laying out the code reference menu", () =>
            {
                if (!menu.IsOpen) return;
                var containers = menu.ItemContainerGenerator;
                for (int i = 0; i + 1 < menu.Items.Count; i++)
                {
                    if (!(containers.ContainerFromIndex(i) is MenuItem copy) || !(containers.ContainerFromIndex(i + 1) is MenuItem insert)) continue;
                    if (!(Named(copy, CopyLabel) && Named(insert, InsertLabel)) &&
                        !(Named(copy, CopyPathsLabel) && Named(insert, InsertPathsLabel))) continue;
                    // Leave both real commands in the menu. The second item uses the unused space to
                    // the right of the first, not a second vertical slot. VS retains both native peers,
                    // hit targets, keyboard bindings and command routing.
                    double height = Math.Max(24, Math.Max(copy.ActualHeight, insert.ActualHeight));
                    Place(copy, copyIcon ??= Icon(KnownMonikers.Copy), height, new Thickness(Gutter, 0, 0, 0));
                    Place(insert, insertIcon ??= Icon(KnownMonikers.InsertSpan), height, new Thickness(Gutter + ButtonWidth, -height, 0, 0));
                    break;
                }
            });
        }

        private static bool Named(MenuItem item, (string Korean, string English) label)
        {
            var name = AutomationProperties.GetName(item);
            return name == label.Korean || name == label.English;
        }

        private static void Place(MenuItem item, ControlTemplate template, double height, Thickness margin)
        {
            item.Template = template;
            item.MinWidth = 0; // VS normally reserves a menu-label column even for an icon-only template.
            item.Width = ButtonWidth;
            item.Height = height;
            item.Margin = margin;
            item.HorizontalAlignment = HorizontalAlignment.Left;
            item.ToolTip = AutomationProperties.GetName(item);
            item.PreviewKeyDown += OnKey;
            item.Unloaded += OnUnloaded;
        }

        private static void OnUnloaded(object sender, RoutedEventArgs e)
        {
            var item = (MenuItem)sender;
            item.PreviewKeyDown -= OnKey;
            item.Unloaded -= OnUnloaded;
            item.ClearValue(Control.TemplateProperty);
            item.ClearValue(FrameworkElement.MinWidthProperty);
            item.ClearValue(FrameworkElement.WidthProperty);
            item.ClearValue(FrameworkElement.HeightProperty);
            item.ClearValue(FrameworkElement.MarginProperty);
            item.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
            item.ClearValue(FrameworkElement.ToolTipProperty);
        }

        private static ControlTemplate Icon(ImageMoniker moniker)
        {
            var hit = new FrameworkElementFactory(typeof(Border), "Hit");
            hit.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            hit.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            hit.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            var image = new FrameworkElementFactory(typeof(CrispImage));
            image.SetValue(CrispImage.MonikerProperty, moniker);
            image.SetValue(FrameworkElement.WidthProperty, 16d);
            image.SetValue(FrameworkElement.HeightProperty, 16d);
            hit.AppendChild(image);
            var template = new ControlTemplate(typeof(MenuItem)) { VisualTree = hit };
            var highlight = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
            highlight.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(EnvironmentColors.CommandBarMenuItemMouseOverBrushKey), "Hit"));
            highlight.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension(EnvironmentColors.CommandBarMenuItemMouseOverBorderBrushKey), "Hit"));
            template.Triggers.Add(highlight);
            return template;
        }

        private static void OnKey(object sender, KeyEventArgs e)
        {
            var item = (MenuItem)sender;
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            int step;
            if (e.Key == Key.Right && item.Template == copyIcon) step = 1;
            else if (e.Key == Key.Left && item.Template == insertIcon) step = -1;
            else return;
            var containers = ItemsControl.ItemsControlFromItemContainer(item).ItemContainerGenerator;
            if (containers.ContainerFromIndex(containers.IndexFromContainer(item) + step) is MenuItem adjacent)
                e.Handled = adjacent.Focus();
        }
    }
}
