using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        private static readonly (string Korean, string English) PompLabel = ("POMP", "POMP");
        private static readonly ImageMoniker PompIconMoniker = new ImageMoniker
        {
            Guid = PompGuids.Images,
            Id = PompCommandIds.PompIcon,
        };
        private const double Gutter = 24, ButtonWidth = 32;
        private static readonly ConditionalWeakTable<MenuItem, SavedPopupPlacement> savedPlacements = new ConditionalWeakTable<MenuItem, SavedPopupPlacement>();
        private static readonly CustomPopupPlacementCallback LeftCascadePlacement = (popupSize, targetSize, offset) => new[]
        {
            new CustomPopupPlacement(new Point(-popupSize.Width, 0), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(targetSize.Width, 0), PopupPrimaryAxis.Horizontal),
        };
        private static ControlTemplate? copyIcon, insertIcon;
        private static bool installed;

        internal static void Install()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (installed) return;
            installed = true;
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(OnOpened));
            EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent, new RoutedEventHandler(OnSubmenuOpened));
            EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuClosedEvent, new RoutedEventHandler(OnSubmenuClosed));
        }

        private static void OnOpened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            // The shell binds automation names when it generates the item containers, after Opened.
            UiDispatch.Defer(DispatcherPriority.Loaded, "Laying out the code reference menu", () =>
            {
                if (!menu.IsOpen) return;
                var containers = menu.ItemContainerGenerator;
                bool placedRefRow = false;
                for (int i = 0; i < menu.Items.Count; i++)
                {
                    if (!(containers.ContainerFromIndex(i) is MenuItem item)) continue;
                    if (!placedRefRow && i + 1 < menu.Items.Count && containers.ContainerFromIndex(i + 1) is MenuItem insert &&
                        ((Named(item, CopyLabel) && Named(insert, InsertLabel)) ||
                         (Named(item, CopyPathsLabel) && Named(insert, InsertPathsLabel))))
                    {
                        // Leave both real commands in the menu. The second item uses the unused space to
                        // the right of the first, not a second vertical slot. VS retains both native peers,
                        // hit targets, keyboard bindings and command routing.
                        double height = Math.Max(24, Math.Max(item.ActualHeight, insert.ActualHeight));
                        Place(item, copyIcon ??= Icon(KnownMonikers.Copy), height, new Thickness(Gutter, 0, 0, 0));
                        Place(insert, insertIcon ??= Icon(KnownMonikers.InsertSpan), height, new Thickness(Gutter + ButtonWidth, -height, 0, 0));
                        placedRefRow = true;
                        continue;
                    }

                    if (IsPompMenu(item) && (item.HasItems || item.Role == MenuItemRole.SubmenuHeader))
                    {
                        AttachPompIcon(item);
                    }
                }
            });
        }

        private static bool Named(MenuItem item, (string Korean, string English) label)
        {
            var name = AutomationProperties.GetName(item);
            return Pomp.Hosting.PompLanguage.IsLabel(name, label.Korean, label.English);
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

        private static void AttachPompIcon(MenuItem item)
        {
            if (HasVisibleIcon(item)) return;
            item.Icon = new CrispImage
            {
                Moniker = PompIconMoniker,
                Width = 16d,
                Height = 16d,
            };
            item.Unloaded += OnPompIconUnloaded;
        }

        private static bool HasVisibleIcon(MenuItem item)
        {
            if (item.Icon == null) return false;
            if (item.Icon is CrispImage image) return image.Moniker.Guid != Guid.Empty;
            return true;
        }

        private static void OnPompIconUnloaded(object sender, RoutedEventArgs e)
        {
            var item = (MenuItem)sender;
            item.Unloaded -= OnPompIconUnloaded;
            if (item.Icon is CrispImage image &&
                image.Moniker.Guid == PompIconMoniker.Guid &&
                image.Moniker.Id == PompIconMoniker.Id)
            {
                item.ClearValue(MenuItem.IconProperty);
            }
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
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45d, "Hit"));
            template.Triggers.Add(disabled);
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

        private static void OnSubmenuOpened(object sender, RoutedEventArgs e)
        {
            if (!(sender is MenuItem item) || !ReferenceEquals(sender, e.OriginalSource)) return;

            if (IsPompMenu(item))
            {
                // Wait until POMP's popup is measured and placed on screen before reading its coordinates.
                UiDispatch.Defer(DispatcherPriority.Loaded, "Aligning the POMP submenu cascade direction", () =>
                {
                    if (!item.IsSubmenuOpen || PresentationSource.FromVisual(item) == null) return;
                    UpdatePompChildSubmenus(item, IsSubmenuOpenedLeft(item));
                });
                return;
            }

            if (ItemsControl.ItemsControlFromItemContainer(item) is MenuItem parent && IsPompMenu(parent))
            {
                if (PresentationSource.FromVisual(item) != null && PresentationSource.FromVisual(parent) != null)
                {
                    if (IsPositionedLeftOf(item, parent)) ApplyLeftCascade(item, repositionIfOpen: true);
                }
                else
                {
                    UiDispatch.Defer(DispatcherPriority.Loaded, "Aligning the POMP child submenu", () =>
                    {
                        if (item.IsSubmenuOpen && IsPositionedLeftOf(item, parent))
                            ApplyLeftCascade(item, repositionIfOpen: true);
                    });
                }
            }
        }

        private static void OnSubmenuClosed(object sender, RoutedEventArgs e)
        {
            if (!(sender is MenuItem item) || !ReferenceEquals(sender, e.OriginalSource)) return;

            RestoreChildPlacement(item);
            if (IsPompMenu(item))
            {
                RestorePompChildSubmenus(item);
            }
        }

        private static bool IsPompMenu(MenuItem item)
        {
            return Named(item, PompLabel) || (item.Header is string header && header == PompLabel.English);
        }

        private static bool IsSubmenuOpenedLeft(MenuItem pomp)
        {
            if (!TryGetScreenX(pomp, out double pompX)) return false;

            var containers = pomp.ItemContainerGenerator;
            for (int i = 0; i < pomp.Items.Count; i++)
            {
                if (containers.ContainerFromIndex(i) is UIElement child &&
                    child.IsVisible &&
                    TryGetScreenX(child, out double childX))
                {
                    return childX < pompX;
                }
            }

            if (FindSubmenuPopup(pomp) is Popup popup &&
                popup.Child is Visual popupChild &&
                TryGetScreenX(popupChild, out double popupX))
            {
                return popupX < pompX;
            }

            return false;
        }

        private static bool IsPositionedLeftOf(Visual child, Visual parent)
        {
            return TryGetScreenX(child, out double childX) &&
                   TryGetScreenX(parent, out double parentX) &&
                   childX < parentX;
        }

        private static bool TryGetScreenX(Visual visual, out double x)
        {
            if (PresentationSource.FromVisual(visual) == null)
            {
                x = 0;
                return false;
            }
            x = visual.PointToScreen(new Point(0, 0)).X;
            return true;
        }

        private static void UpdatePompChildSubmenus(MenuItem pomp, bool openedLeft)
        {
            var containers = pomp.ItemContainerGenerator;
            for (int i = 0; i < pomp.Items.Count; i++)
            {
                if (!(containers.ContainerFromIndex(i) is MenuItem child) || !child.HasItems) continue;
                if (openedLeft) ApplyLeftCascade(child, repositionIfOpen: child.IsSubmenuOpen);
                else RestoreChildPlacement(child);
            }
        }

        private static void RestorePompChildSubmenus(MenuItem pomp)
        {
            var containers = pomp.ItemContainerGenerator;
            for (int i = 0; i < pomp.Items.Count; i++)
            {
                if (containers.ContainerFromIndex(i) is MenuItem child)
                    RestoreChildPlacement(child);
            }
        }

        private static Popup? FindSubmenuPopup(MenuItem item)
        {
            item.ApplyTemplate();
            return item.Template?.FindName("PART_Popup", item) as Popup;
        }

        private static void ApplyLeftCascade(MenuItem child, bool repositionIfOpen)
        {
            var popup = FindSubmenuPopup(child);
            if (popup == null) return;

            bool alreadyCustom = popup.Placement == PlacementMode.Custom &&
                                 ReferenceEquals(popup.CustomPopupPlacementCallback, LeftCascadePlacement);

            if (!savedPlacements.TryGetValue(child, out var saved))
            {
                saved = new SavedPopupPlacement(popup);
                savedPlacements.Add(child, saved);
                child.Unloaded += OnCascadeChildUnloaded;
            }
            else if (!ReferenceEquals(saved.Popup, popup))
            {
                saved.Restore();
                savedPlacements.Remove(child);
                saved = new SavedPopupPlacement(popup);
                savedPlacements.Add(child, saved);
            }

            if (!alreadyCustom)
            {
                popup.Placement = PlacementMode.Custom;
                popup.CustomPopupPlacementCallback = LeftCascadePlacement;
                if (repositionIfOpen)
                {
                    bool hasLocalOffset = popup.ReadLocalValue(Popup.HorizontalOffsetProperty) != DependencyProperty.UnsetValue;
                    double h = popup.HorizontalOffset;
                    popup.HorizontalOffset = h + 0.1;
                    if (hasLocalOffset) popup.HorizontalOffset = h;
                    else popup.ClearValue(Popup.HorizontalOffsetProperty);
                }
            }
        }

        private static void RestoreChildPlacement(MenuItem child)
        {
            if (!savedPlacements.TryGetValue(child, out var saved)) return;
            savedPlacements.Remove(child);
            child.Unloaded -= OnCascadeChildUnloaded;
            saved.Restore();
        }

        private static void OnCascadeChildUnloaded(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem child) RestoreChildPlacement(child);
        }

        private sealed class SavedPopupPlacement
        {
            public Popup Popup { get; }
            public bool HasLocalPlacement { get; }
            public PlacementMode Placement { get; }
            public bool HasLocalCallback { get; }
            public CustomPopupPlacementCallback? Callback { get; }

            public SavedPopupPlacement(Popup popup)
            {
                Popup = popup;
                HasLocalPlacement = popup.ReadLocalValue(Popup.PlacementProperty) != DependencyProperty.UnsetValue;
                Placement = popup.Placement;
                HasLocalCallback = popup.ReadLocalValue(Popup.CustomPopupPlacementCallbackProperty) != DependencyProperty.UnsetValue;
                Callback = popup.CustomPopupPlacementCallback;
            }

            public void Restore()
            {
                if (HasLocalPlacement) Popup.Placement = Placement;
                else Popup.ClearValue(Popup.PlacementProperty);

                if (HasLocalCallback) Popup.CustomPopupPlacementCallback = Callback;
                else Popup.ClearValue(Popup.CustomPopupPlacementCallbackProperty);
            }
        }
    }
}
