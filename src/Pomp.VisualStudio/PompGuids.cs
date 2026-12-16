using System;

namespace Pomp.VisualStudio
{
    /// <summary>GUIDs shared by the package attributes, the VSCT file and the command wiring.</summary>
    internal static class PompGuids
    {
        /// <summary>Package GUID; must equal <c>guidPompPackage</c> in Pomp.vsct.</summary>
        public const string PackageGuidString = "02f7219a-95d5-4512-bade-dc77eb05f090";

        /// <summary>Command set GUID; must equal <c>guidPompCmdSet</c> in Pomp.vsct.</summary>
        public const string CommandSetGuidString = "c5eb69b1-9b4c-4566-b74f-30adaf961614";

        public const string ToolWindowGuidString = "4eafd046-a7af-4046-bddb-e2703e65731f";

        public const string OptionsPageGuidString = "2bc18b3b-ff11-4062-83ca-4625528c3e9d";

        /// <summary><see cref="PompRemoteLoaderPackage"/>: loads with a solution, and loads POMP only for messenger connections.</summary>
        public const string RemoteLoaderPackageGuidString = "d02fa7d9-1246-438d-aeb0-b3077cd2d1d7";

        /// <summary>The service <see cref="SPompServices"/> that <see cref="PompPackage"/> proffers.</summary>
        public const string ServicesServiceGuidString = "454b683c-50d4-418e-83ab-37c140bf2435";

        public static readonly Guid CommandSet = new Guid(CommandSetGuidString);
    }

    /// <summary>Command IDs; must match the IDSymbols of <c>guidPompCmdSet</c> in Pomp.vsct.</summary>
    internal static class PompCommandIds
    {
        // View > Other Windows > POMP.
        public const int ShowChatView = 0x0100;

        // The code editor's POMP menu: chat (open, new conversation, focus), Ask POMP beside it, code actions and toggles.
        public const int OpenPomp = 0x0101;

        public const int NewSession = 0x0102;

        public const int ToggleFocus = 0x0103;
        public const int InlineEdit = 0x0104;

        public const int ExplainCode = 0x0105;
        public const int ReviewCode = 0x0106;
        public const int AddFileToContext = 0x0108;
        public const int ToggleInlineCompletions = 0x0109;
        public const int ToggleCodeCaptions = 0x010A;
        public const int FixCode = 0x010B;
        public const int WriteTests = 0x010C;
        // The editor menu's "add to knowledge": the selected lines go to the chat window's knowledge form.
        public const int KnowledgeTag = 0x010E;
        public const int ToggleLiveFollow = 0x0110;
        public const int ToggleLiveBookmarks = 0x0111;
        public const int ToggleLiveChanges = 0x0112;
        public const int CleanupPompBookmarks = 0x0113;
        public const int ClearLiveChanges = 0x0114;
        public const int RequestFiles = 0x0115;
        // Separate menu commands carry their origin even when opening a context menu changes ActiveWindow.
        public const int RequestEditorFiles = 0x0116;
        public const int AddExplorerFilesToContext = 0x0118;
        public const int CopyCodeReference = 0x0119;
        public const int InsertCodeReference = 0x011A;
        public const int ExplainExplorerSelection = 0x011B;
        public const int ReviewExplorerSelection = 0x011C;
        public const int FixExplorerSelection = 0x011D;
        public const int WriteExplorerTests = 0x011E;
        public const int AskExplorer = 0x011F;
        public const int CopyExplorerPaths = 0x0120;
        public const int InsertExplorerPaths = 0x0121;
        public const int ExplorerMenu = 0x1103;
        public const int ExplorerTargetMenu = 0x1104;

        // Separate dynamic ranges preserve the command's origin when a popup changes the active window.
        public const int SendToTargetMenu = 0x1102;
        public const int SendToTargetStart = 0x2000;
        public const int ExplorerTargetStart = 0x2100;
    }
}
