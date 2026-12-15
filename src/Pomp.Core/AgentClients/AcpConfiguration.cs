using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Features;
using Pomp.Internal;
using Pomp.Ui;

namespace Pomp.AgentClients
{
    /// <summary>One complete ACP configOptions snapshot. Only advertised choices are writable.</summary>
    internal sealed class AcpConfiguration
    {
        private const string Provider = AcpCatalog.Provider;
        private readonly HashSet<string> _models = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _levels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public JArray Models { get; } = new JArray();
        public ModelInfoPayload Model { get; private set; } = new ModelInfoPayload { Provider = Provider };
        public JArray ThinkingLevels { get; } = new JArray();
        public string? Thinking { get; }
        internal JArray Modes { get; } = new JArray();
        internal string? Mode { get; }

        public AcpConfiguration(JArray? options, JObject? session = null)
        {
            JObject? model = null, thought = null;
            if (options != null)
            {
                foreach (var option in options.Children<JObject>())
                {
                    if (option.GetString("type") != "select") continue;
                    switch (option.GetString("id"))
                    {
                        case "model": model = option; break;
                        case "thought_level": thought = option; break;
                        case "mode":
                            foreach (var entry in Choices(option))
                                if (entry.GetString("value") is string mode && mode is "default" or "plan" or "accept-edits" or "auto") Modes.Add(mode);
                            Mode = option.GetString("currentValue");
                            break;
                    }
                }
            }

            foreach (var choice in Choices(thought))
            {
                var level = SetupSanitize.Token(choice.GetString("value"));
                if (level == null || _levels.ContainsKey(level)) continue;
                _levels.Add(level, level);
                ThinkingLevels.Add(level.ToLowerInvariant());
            }
            Thinking = SetupSanitize.Token(thought.GetString("currentValue"))?.ToLowerInvariant();

            Model.Id = ModelId(model.GetString("currentValue")) ?? string.Empty;
            foreach (var choice in Choices(model))
            {
                var id = ModelId(choice.GetString("value"));
                if (id == null) continue;
                var name = SetupSanitize.Line(choice.GetString("name"), 200) ?? id;
                var window = AcpUsage.Window(choice);
                if (id == Model.Id)
                {
                    Model.Name = name;
                    Model.ContextWindow = window;
                }
                if (AcpCatalog.IsOrchestratorPreset(id) || !_models.Add(id)) continue;
                var row = new JObject
                {
                    ["provider"] = Provider, ["id"] = id, ["name"] = name,
                    // The available effort variants belong to the current model, not every account model.
                    ["thinkingLevels"] = id == Model.Id ? ThinkingLevels : new JArray(),
                };
                if (window.HasValue) row["contextWindow"] = window;
                Models.Add(row);
            }

            if (Models.Count == 0)
            {
                // The selector means "use the CLI as configured", not a writable ACP model option.
                Model.Id = "default";
                Model.Name = SetupText.Get("Antigravity CLI 기본 모델", "Antigravity CLI default");
                Models.Add(new JObject
                {
                    ["provider"] = Provider, ["id"] = Model.Id, ["name"] = Model.Name, ["thinkingLevels"] = ThinkingLevels,
                });
            }
            Model.ContextWindow ??= AcpUsage.Window(model) ?? AcpUsage.Window(session);
            var models = session.GetObject("models");
            if (Model.ContextWindow == null && models.GetArray("availableModels") is JArray available)
            {
                var current = model == null ? models.GetString("currentModelId") : Model.Id;
                foreach (var item in available.Children<JObject>())
                    if (current != null && item.GetString("modelId") == current) { Model.ContextWindow = AcpUsage.Window(item); break; }
            }
        }

        // A legacy current_model_update can precede (or replace) a new config snapshot.
        // Keep only advertised selectors; effort choices belonged to the previous model.
        internal AcpConfiguration? ForModel(string? id)
        {
            if (id == null || !_models.Contains(id)) return null;
            if (id == Model.Id) return this;
            var row = Models.Children<JObject>().First(item => item.GetString("id") == id);
            return new AcpConfiguration(this, row);
        }

        private AcpConfiguration(AcpConfiguration previous, JObject row)
        {
            _models = previous._models;
            Models = previous.Models;
            Modes = previous.Modes;
            Mode = previous.Mode;
            Model = new ModelInfoPayload
            {
                Provider = Provider, Id = row.GetString("id")!, Name = row.GetString("name"), ContextWindow = AcpUsage.Window(row),
            };
        }

        // Never mutate a model object that may already belong to a posted session/info.
        internal void SetWindow(long size)
        {
            if (Model.ContextWindow != size)
                Model = new ModelInfoPayload { Provider = Provider, Id = Model.Id, Name = Model.Name, ContextWindow = size };
        }

        public string WireValue(string configId, string value)
        {
            if (configId == "model" && _models.Contains(value)) return value;
            if (configId == "mode" && Modes.Values<string>().Contains(value)) return value;
            if (configId == "thought_level" && _levels.TryGetValue(value, out var raw)) return raw;
            throw AcpRpcException.FromAgent(-32602);
        }

        // Never send a shortened or otherwise altered opaque model ID back to the agent.
        private static string? ModelId(string? id) => id != null && id.Length <= 200 && SetupSanitize.Line(id, 200) == id ? id : null;

        private static IEnumerable<JObject> Choices(JObject? option)
        {
            if (option.GetArray("options") is not JArray choices) yield break;
            foreach (var item in choices.Children<JObject>())
            {
                if (item["options"] is JArray group)
                {
                    foreach (var choice in group.Children<JObject>()) yield return choice;
                }
                else yield return item;
            }
        }
    }
}
