using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Pomp.Hosting;

namespace Pomp.VisualStudio.Editor
{
    /// <summary>
    /// A message in the VS theme with only the buttons it needs. The shell's own message box adds a copy button to its title bar in
    /// VS 2022. Escape and Alt+F4 answer No.
    /// </summary>
    internal sealed class PompMessageDialog : DialogWindow
    {
        private PompMessageDialog(string message, bool question)
        {
            Title = "POMP";
            WindowStyle = WindowStyle.None;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            HasMaximizeButton = false;
            HasMinimizeButton = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = InlineEditPrompt.Themed(EnvironmentColors.ToolWindowBackgroundColorKey);
            Foreground = InlineEditPrompt.Themed(EnvironmentColors.ToolWindowTextColorKey);
            BorderBrush = InlineEditPrompt.Themed(EnvironmentColors.ToolWindowBorderColorKey);
            BorderThickness = new Thickness(1);

            var style = InlineEditPrompt.ButtonStyle();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            Button Add(string label, bool answer)
            {
                var button = new Button { Content = label, MinWidth = 88, Margin = new Thickness(8, 0, 0, 0), Style = style };
                button.Click += (_, __) => DialogResult = answer;
                buttons.Children.Add(button);
                return button;
            }
            if (question) Add(PompLanguage.Pick("예", "Yes"), true);
            var safe = Add(question ? PompLanguage.Pick("아니요", "No") : PompLanguage.Pick("확인", "OK"), false);
            safe.IsCancel = true;
            safe.IsDefault = true;
            safe.Tag = "primary";

            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Margin = new Thickness(0, 8, 0, 0) });
            panel.Children.Add(buttons);
            Content = panel;
            AutomationProperties.SetHelpText(this, message);
            Loaded += (_, __) => safe.Focus();
        }

        /// <inheritdoc />
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            InlineEditPrompt.RemoveDialogFrame(this);
        }

        /// <summary>True only for an explicit Yes.</summary>
        internal static bool Confirm(string message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return new PompMessageDialog(message, question: true).ShowModal() == true;
        }

        internal static void Show(string message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            new PompMessageDialog(message, question: false).ShowModal();
        }
    }
}
