using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Pomp.Tools;

namespace Pomp.Hosting
{
    /// <summary>
    /// POMP's control tools. A native chat offers them to omp next to the registry's host tools and runs them inside the session; an ACP
    /// chat lists the same definitions on its MCP endpoint. They are not registry tools, so no list holds them twice.
    /// </summary>
    internal static class HostControlTools
    {
        internal const string DelegateTask = "delegate_task";
        internal const string TaskStatus = "task_status";
        internal const string TaskCancel = "task_cancel";
        internal const string RunTeam = "run_team";
        internal const string Computer = "computer";
        /// <summary>Only a team member's own private engine has it.</summary>
        internal const string TeamMessage = "team_message";
        internal const int TaskChars = 16000;
        internal const int TeamMessageChars = 4000;

        /// <summary>
        /// Allowed in the config overlay: POMP gates what they start itself. Screen control is left out so the engine keeps its own
        /// approval policy for it (the computer guard refuses an <c>allow</c>); the host answers that prompt.
        /// </summary>
        internal static readonly string[] PreApproved = { DelegateTask, TaskStatus, TaskCancel, RunTeam };

        internal static HostToolDefinition Delegate() => Tool(DelegateTask,
            "In Ultra, start independent POMP workers in parallel. Give each a self-contained assignment, with disjoint files. The user controls their role and model. Returns task IDs; collect each with task_status.",
            "tasks", Strings(PompModePolicy.MaxUltraWorkersLimit, TaskChars));

        internal static HostToolDefinition Status() => Tool(TaskStatus,
            "Wait for one of this request's delegated tasks and receive its final report. If still running, call again to wait.", "taskId", Id());

        internal static HostToolDefinition Cancel() => Tool(TaskCancel, "Cancel one of this request's delegated tasks.", "taskId", Id());

        internal static HostToolDefinition Team() => Tool(RunTeam,
            "Run the user-selected POMP team on the current request and collect its reports. Only in a team conversation.");

        internal static HostToolDefinition Desktop() => new HostToolDefinition
        {
            Name = Computer,
            Description = "POMP desktop, only when the user enables screen control in this chat. Call screenshot before each input; x,y are pixels in that image. Scroll delta is signed notches (up positive). Use text for type or a single key chord such as Ctrl+S. Never interact with authorization prompts.",
            Parameters = new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JArray("action"),
                ["properties"] = new JObject
                {
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray("screenshot", "click", "doubleClick", "rightClick", "move", "scroll", "type", "key") },
                    ["x"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["y"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["delta"] = new JObject { ["type"] = "integer", ["minimum"] = -20, ["maximum"] = 20 },
                    ["text"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 1000 },
                },
            },
        };

        /// <summary>What a native chat offers to omp; screen control only where the host can see and operate the desktop.</summary>
        internal static IReadOnlyList<HostToolDefinition> NativeDefinitions(bool desktop)
        {
            var start = Delegate();
            start.Description = "In Ultra, delegate independent assignments. Supply one role name per task in roles (defaults to pomp). A user-selected role takes precedence; a model pin changes only the model. Excess tasks wait. Collect each ID with task_status.";
            start.Parameters["properties"]!["roles"] = new JObject
            {
                ["type"] = "array", ["minItems"] = 1, ["maxItems"] = PompModePolicy.MaxUltraWorkersLimit,
                ["items"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 128 },
            };
            var tools = new List<HostToolDefinition> { start, Status(), Cancel(), Team() };
            if (desktop) tools.Add(Desktop());
            // With tools.commands off every enabled tool is top-level; a discoverable one would have to be found first.
            foreach (var tool in tools) tool.LoadMode = "essential";
            return tools;
        }

        internal static bool IsNative(string? name, bool desktop) =>
            name is DelegateTask or TaskStatus or TaskCancel or RunTeam || desktop && name == Computer;

        internal static HostToolDefinition TeamMessageTool(IReadOnlyList<string> teammates) => new HostToolDefinition
        {
            Name = TeamMessage, LoadMode = "essential",
            Description = "Send a finding or question to a teammate who is working on this request. Limited per run; do not send acknowledgements.",
            Parameters = new JObject
            {
                ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JArray("to", "message"),
                ["properties"] = new JObject
                {
                    ["to"] = new JObject { ["type"] = "string", ["enum"] = new JArray(teammates) },
                    ["message"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = TeamMessageChars },
                },
            },
        };

        internal static JObject Id() => new JObject { ["type"] = "string", ["maxLength"] = 64 };

        internal static JObject Strings(int max, int chars) => new JObject
        {
            ["type"] = "array", ["minItems"] = 1, ["maxItems"] = max, ["uniqueItems"] = true,
            ["items"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = chars },
        };

        /// <summary>A tool with no argument, or one required argument <paramref name="key"/> with the schema <paramref name="value"/>.</summary>
        internal static HostToolDefinition Tool(string name, string description, string? key = null, JObject? value = null)
        {
            var properties = new JObject();
            var schema = new JObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
            if (key != null) { properties[key] = value; schema["required"] = new JArray(key); }
            return new HostToolDefinition { Name = name, Description = description, Parameters = schema };
        }
    }
}
