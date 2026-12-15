using System.Threading;

namespace Pomp.Features
{
    /// <summary>Optional host support for reading and operating the interactive desktop.</summary>
    public interface IDesktopControl
    {
        DesktopSnapshot Capture(CancellationToken token);
        void Input(DesktopSnapshot screen, DesktopInput input, CancellationToken token);
    }

    public sealed class DesktopSnapshot
    {
        public DesktopSnapshot(byte[] jpeg, int width, int height, object? state = null)
        {
            Jpeg = jpeg;
            Width = width;
            Height = height;
            State = state;
        }

        public byte[] Jpeg { get; }
        public int Width { get; }
        public int Height { get; }

        /// <summary>Host-private information for mapping input back to the captured desktop.</summary>
        public object? State { get; }
    }

    public sealed class DesktopInput
    {
        public DesktopInput(string action, int x = 0, int y = 0, string? text = null, int delta = 0, bool restoreFocus = false)
        {
            Action = action;
            X = x;
            Y = y;
            Text = text;
            Delta = delta;
            RestoreFocus = restoreFocus;
        }

        public string Action { get; }
        public int X { get; }
        public int Y { get; }
        public string? Text { get; }

        /// <summary>Vertical wheel notches, positive up.</summary>
        public int Delta { get; }

        /// <summary>Only for an explicitly approved action whose prompt may have taken focus.</summary>
        public bool RestoreFocus { get; }
    }
}
