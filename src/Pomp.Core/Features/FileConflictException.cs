using System;

namespace Pomp.Features
{
    /// <summary>The file changed since it was read: the page offers to load it again.</summary>
    public sealed class FileConflictException : InvalidOperationException
    {
        public FileConflictException(string message) : base(message) { }
    }
}
