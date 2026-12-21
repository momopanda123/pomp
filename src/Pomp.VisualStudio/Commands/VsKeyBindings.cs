using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.Settings;
using Microsoft.VisualStudio.Threading;
using Pomp.Diagnostics;
using Pomp.Hosting;
using Pomp.Ui;
using Pomp.VisualStudio.Composition;
using Task = System.Threading.Tasks.Task;

namespace Pomp.VisualStudio.Commands
{
    /// <summary>
    /// Reconciles POMP shortcuts with Environment › Keyboard. VS owns the user's bindings; only the shortcut
    /// installed by this package is replaced when the corresponding POMP option changes.
    /// </summary>
    internal sealed class VsKeyBindings
    {
        private static readonly (int Id, Func<EditorShortcutsPayload, string> Chord, bool Global)[] Map =
        {
            (PompCommandIds.OpenPomp, s => s.OpenPomp, true),
            (PompCommandIds.NewSession, s => s.NewConversation, true),
            (PompCommandIds.ToggleFocus, s => s.ToggleFocus, true),
            (PompCommandIds.ToggleLiveFollow, s => s.LiveFollow, true),
            (PompCommandIds.ToggleLiveBookmarks, s => s.LiveBookmarks, true),
            (PompCommandIds.RequestFiles, s => s.RequestFiles, true),
            (PompCommandIds.AddFileToContext, s => s.AddFileToContext, false),
            (PompCommandIds.InlineEdit, s => s.InlineEdit, false),
            (PompCommandIds.KnowledgeTag, s => s.KnowledgeTag, false),
        };

        private readonly PompPackage package;
        private readonly PompServices services;
        private const string Collection = @"Pomp\ShortcutBindings";
        private EditorShortcutsPayload? requested;
        private int generation;
        // The first start of a new VS instance (or the first after installing) refuses some bindings for that whole session; every start
        // applies them again, so the next start sets them. Refused bindings are tried again a few times, 20 s apart, and reported once.
        private const int MaxAttempts = 4;
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

        private VsKeyBindings(PompPackage package, PompServices services)
        {
            this.package = package;
            this.services = services;
        }

        /// <summary>Applies the current options now and again after every options apply.</summary>
        public static VsKeyBindings Install(PompPackage package, PompServices services)
        {
            var bindings = new VsKeyBindings(package, services);
            services.Settings.Changed += (sender, args) => bindings.Schedule();
            bindings.Schedule();
            return bindings;
        }

        private void Schedule(int attempt = 1, int request = 0)
        {
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var token = package.DisposalToken;
                    if (attempt > 1) await Task.Delay(RetryDelay, token);
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                    var shortcuts = (services.Settings as IEditorShortcutSettings)?.EditorShortcuts ?? new EditorShortcutsPayload();
                    if (attempt == 1)
                    {
                        var last = requested;
                        if (last != null && Map.All(entry => entry.Chord(last) == entry.Chord(shortcuts))) return;
                        requested = shortcuts;
                        request = ++generation;
                    }
                    if (request == generation && await ApplyAsync(shortcuts, request, attempt == MaxAttempts, token) && attempt < MaxAttempts)
                        Schedule(attempt + 1, request);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (request == generation) requested = null;
                    services.Logger.Warn("Applying the POMP key bindings failed: " + ex.Message);
                }
            });
        }

        /// <summary>True when some binding was refused (and should be tried again).</summary>
        private async Task<bool> ApplyAsync(EditorShortcutsPayload shortcuts, int request, bool lastAttempt, CancellationToken token)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!(await package.GetServiceAsync(typeof(SDTE)) is DTE2 dte) || request != generation) return false;
            var scopes = ScopeNames(dte);
            var store = new ShellSettingsManager(package).GetWritableSettingsStore(Microsoft.VisualStudio.Settings.SettingsScope.UserSettings);
            if (!store.CollectionExists(Collection)) store.CreateCollection(Collection);
            var conflicts = new ShortcutConflicts(scopes.Global, scopes.TextEditor);
            var pending = new Dictionary<int, Command>();
            var changed = 0; var refused = new List<string>(); string? reason = null;

            bool Write(Command command, object[] bindings)
            {
                try { command.Bindings = bindings; return true; }
                catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
                {
                    refused.Add(command.Name);
                    reason ??= ex.Message;
                    return false;
                }
            }

            var commands = dte.Commands;
            var group = PompGuids.CommandSet.ToString("B");
            foreach (var entry in Map)
            {
                var slot = entry.Id.ToString("X");
                Command command;
                object[] current;
                try
                {
                    command = commands.Item(group, entry.Id);
                    current = (object[]?)command.Bindings ?? Array.Empty<object>();
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException or NotImplementedException)
                {
                    services.Logger.Debug("POMP command 0x" + slot + " has no binding slot: " + ex.Message);
                    continue;
                }
                var previous = store.PropertyExists(Collection, slot) ? store.GetString(Collection, slot) : null;
                var scope = entry.Global ? scopes.Global : scopes.TextEditor;
                var wanted = UiShortcutChords.VsBinding(entry.Chord(shortcuts), scope);
                var plan = ShortcutBindings.Plan(current, ShortcutBindings.Localize(previous, scope), wanted);
                if (plan.AssignsKey)
                {
                    pending.Add(entry.Id, command);
                    conflicts.Stage(entry.Id, current, plan);
                }
                else if (plan.State != previous || plan.Replacement != null)
                {
                    if (plan.Replacement != null)
                    {
                        if (!Write(command, plan.Replacement)) continue;
                        changed++;
                    }
                    store.SetString(Collection, slot, plan.State);
                }
            }

            if (pending.Count > 0)
            {
                await CheckConflictsAsync(commands, pending, conflicts, request, token);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (request != generation) return false;
                var snapshot = new Dictionary<int, object[]>(pending.Count);
                foreach (var entry in pending)
                    snapshot.Add(entry.Key, (object[]?)entry.Value.Bindings ?? Array.Empty<object>());
                conflicts.Apply(id => snapshot[id],
                    (id, bindings) => Write(pending[id], bindings),
                    (id, state) => { store.SetString(Collection, id.ToString("X"), state); changed++; });
                if (conflicts.Blocked.Count != 0)
                {
                    var keys = string.Join(", ", conflicts.Blocked);
                    services.Logger.Warn("POMP keyboard shortcuts already in use: " + keys);
                    if (await package.GetServiceAsync(typeof(SVsStatusbar)) is IVsStatusbar statusbar && request == generation)
                        statusbar.SetText(PompLanguage.Pick("POMP: 단축키 충돌: ", "POMP: shortcuts in use: ") + keys);
                }
            }

            if (changed > 0) services.Logger.Info("POMP key bindings applied (" + changed + " changed).");
            if (refused.Count > 0)
            {
                if (!lastAttempt) services.Logger.Info("POMP key bindings: " + refused.Count + " refused, trying again in " + (int)RetryDelay.TotalSeconds + " s.");
                else services.Logger.Warn("Visual Studio refused " + refused.Count + " POMP key bindings this session (" + string.Join(", ", refused)
                    + "): " + reason + " They are applied again at the next start.");
            }
            return refused.Count > 0;
        }

        // DTE has no reverse lookup. As in VsGlobalKeys, yield between batches, and only scan when assigning new keys.
        private async Task CheckConflictsAsync(EnvDTE.Commands commands, Dictionary<int, Command> pending,
            ShortcutConflicts conflicts, int request, CancellationToken token)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var count = commands.Count;
            for (var index = 1; index <= count; index++)
            {
                try
                {
                    var command = commands.Item(index);
                    if (command.Bindings is object[] { Length: > 0 } bindings &&
                        !(pending.ContainsKey(command.ID) && Guid.TryParse(command.Guid, out var group) && group == PompGuids.CommandSet))
                        foreach (var binding in bindings)
                            if (binding is string key) conflicts.Observe(key);
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or NotImplementedException)
                {
                    // Some packages expose command slots without a usable DTE command.
                }
                if (index % 200 == 0 && index < count)
                {
                    await TaskScheduler.Default;
                    await Task.Delay(15, token);
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                    if (generation != request) return;
                }
            }
        }

        private static (string Global, string TextEditor)? scopeNames;

        // Binding strings use the IDE's locale, not the POMP option. A built-in command can
        // have any number of user scopes (or none); only the keyboard tables identify them.
        internal static (string Global, string TextEditor) ScopeNames(DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (scopeNames.HasValue) return scopeNames.Value;
            var korean = dte.LocaleID == 1042;
            var shell = Package.GetGlobalService(typeof(SVsShell)) as IVsShell;
            // VS registers the command-set caption for the global table, not its Keyboard
            // caption. The shell's Global string is resource 13018.
            var global = ScopeName(shell, "{5EFC7975-14BC-11CF-9B2B-00AA00573819}", 13018) ?? (korean ? "전역" : "Global");
            var editor = ScopeName(shell, "{8B382828-6202-11D1-8870-0000F87579D2}", 0) ?? (korean ? "텍스트 편집기" : "Text Editor");
            scopeNames = (global, editor);
            return scopeNames.Value;
        }

        private static string? ScopeName(IVsShell? shell, string table, uint resource)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (shell == null) return null;
            try
            {
                using var root = VSRegistry.RegistryRoot(__VsLocalRegistryType.RegType_Configuration);
                using var key = root?.OpenSubKey(@"KeyBindingTables\" + table);
                if (key == null || !Guid.TryParse(key.GetValue("Package") as string, out var packageId)) return null;
                if (resource == 0 && !uint.TryParse((key.GetValue(null) as string)?.TrimStart('#'), out resource)) return null;
                return shell.LoadPackageString(ref packageId, resource, out var name) >= 0 && !string.IsNullOrWhiteSpace(name) ? name : null;
            }
            catch (Exception ex) when (ex is COMException or System.IO.IOException or UnauthorizedAccessException
                or System.Security.SecurityException or InvalidOperationException or NotSupportedException) { return null; }
        }
    }
}
