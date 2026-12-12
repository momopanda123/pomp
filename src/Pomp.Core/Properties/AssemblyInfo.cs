using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Pomp.Core is loaded into devenv.exe; none of its types are meant to be visible to COM.
[assembly: ComVisible(false)]
[assembly: InternalsVisibleTo("AgentRoles")]
