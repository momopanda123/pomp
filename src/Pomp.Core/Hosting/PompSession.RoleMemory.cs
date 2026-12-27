using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.Hosting
{
    // Role memory (docs/architecture.md §8.9): the knowledge assigned to each agent role, handed to the omp extension through
    // POMP_STATE_DIR/role-memory.json (that role's notes in its subagent system prompt, as reference material, and the default
    // knowledge in every subagent's), and the default plus the conversation's selected knowledge through session-knowledge.json
    // (the main session's system prompt).
    public sealed partial class PompSession
    {
        internal const string RoleMemoryFileName = "role-memory.json";
        internal const string SessionKnowledgeFileName = "session-knowledge.json";
        private const int RoleMemoryNotes = 10;
        private const int RoleMemoryChars = 8000;
        /// <summary>The knowledge one session's system prompt carries (defaults and the selection together); the extension reads within the same bounds.</summary>
        private const int KnowledgeItems = 20;
        private const int KnowledgeChars = 24000;

        private string? _roleMemoryDirectory;

        /// <summary>Serializes this engine's snapshot reads and writes against other tabs' updates and disposal.</summary>
        private readonly object _knowledgeStateFileLock = new object();

        internal event Action<PompSession>? KnowledgeStoreMutated;

        private void OnKnowledgeStoreMutated() => KnowledgeStoreMutated?.Invoke(this);

        // The store is shared; selection, engine context files and the visible state belong to this conversation.
        internal void RefreshSharedKnowledge()
        {
            var root = Volatile.Read(ref _trustedKnowledgeRoot);
            if (root.Length == 0) return;
            RestoreKnowledgeSelection(root);
            WriteKnowledgeContext();
            PublishKnowledgeChanged();
            if (_ui.IsReady) _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null), UiDelivery.State);
        }

        /// <summary>At each omp start, before the spawn: the directory the extension reads, with the current notes.</summary>
        private void PrepareRoleMemory(string stateDirectory)
        {
            lock (_stateLock) _roleMemoryDirectory = stateDirectory;
            WriteKnowledgeContext();
        }

        private void WriteKnowledgeContext(bool refreshAcp = true)
        {
            lock (_knowledgeStateFileLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                WriteRoleMemory();
                WriteSessionKnowledge();
            }
            if (refreshAcp) RefreshAcpBrief();
        }

        /// <summary>
        /// Rewrites the file from the store. Never throws: an unreadable store writes no notes (stale memory must not linger), and a
        /// failed write leaves the extension with the previous file or none, which only means less reference material.
        /// </summary>
        private void WriteRoleMemory()
        {
            string? directory; string root; string session;
            lock (_stateLock) { directory = _roleMemoryDirectory; root = _workingDirectory; }
            lock (_knowledgeLock) session = _knowledgeSession;
            if (directory == null) return;
            var roles = new JObject(); var defaults = new JArray();
            try
            {
                if (root.Length > 0 && root == KnowledgeRoot)
                {
                    var store = new KnowledgeStore(_environment.DataDirectory, root, _options.UserHome);
                    var listed = store.List(out var unavailable);
                    if (unavailable && _ui.IsReady && !_options.KnowledgeUpdates.IsRunning(root))
                        _ui.Post(UiMessageTypes.KnowledgeState, KnowledgeView(null), UiDelivery.State);
                    foreach (var pair in KnowledgeStore.RoleKnowledge(listed, RoleMemoryNotes, RoleMemoryChars))
                        roles[pair.Key] = new JArray(pair.Value.Select(note => new JObject { ["title"] = note.Title, ["body"] = note.Body }));
                    // Every agent and team member gets the default knowledge the conversation did not untick in its basket.
                    foreach (var item in ConversationItems(listed, KnowledgeChoiceFor(session), defaultsOnly: true))
                        defaults.Add(new JObject { ["title"] = item.Title, ["body"] = item.Body });
                }
            }
            catch (Exception ex)
            {
                roles = new JObject(); defaults = new JArray();
                _logger.Warn("Role memory was left empty: " + ex.Message);
            }

            WriteStateFile(directory, RoleMemoryFileName, new JObject { ["root"] = root, ["roles"] = roles, ["defaults"] = defaults });
        }

        /// <summary>
        /// Rewrites the conversation's knowledge for the extension: the defaults it did not untick, then what it picked (20 items /
        /// 24,000 chars). Never throws; a failed write leaves the previous file or none, which only means less reference material.
        /// </summary>
        private void WriteSessionKnowledge()
        {
            string? directory; string root; string session;
            lock (_stateLock) { directory = _roleMemoryDirectory; root = _workingDirectory; }
            lock (_knowledgeLock) session = _knowledgeSession;
            if (directory == null) return;
            var items = new JArray();
            try
            {
                if (root.Length > 0 && root == KnowledgeRoot && session.Length > 0)
                {
                    var store = new KnowledgeStore(_environment.DataDirectory, root, _options.UserHome);
                    foreach (var item in ConversationItems(store.List(), KnowledgeChoiceFor(session), turnAuto: KnowledgeTurnAutoFor(session)))
                        items.Add(new JObject { ["title"] = item.Title, ["body"] = item.Body });
                }
            }
            catch (Exception ex)
            {
                items = new JArray();
                _logger.Warn("Session knowledge was left empty: " + ex.Message);
            }

            var context = new JObject { ["root"] = root, ["sessionId"] = session, ["items"] = items };
            if (root.Length > 0 && root == KnowledgeRoot && session.Length > 0)
            {
                var rules = RuleChoicesFor(session);
                if (rules.Length != 0) context["rules"] = new JArray(rules.Select(r => new JObject { ["file"] = r.File, ["hash"] = r.Hash }));
                var leftOut = RulesLeftOutFor(session);
                if (leftOut.Count != 0) context["excludedRules"] = new JArray(leftOut);
            }
            WriteStateFile(directory, SessionKnowledgeFileName, context);
        }

        private void WriteStateFile(string directory, string fileName, JObject content)
        {
            try
            {
                var file = Path.Combine(directory, fileName);
                Directory.CreateDirectory(directory);
                ProjectData.CheckDirectPath(file);
                AtomicFile.WriteAllText(file, content.ToString(Formatting.None));
            }
            catch (Exception ex) { _logger.Warn(fileName + " was not written: " + ex.Message); }
        }
    }
}