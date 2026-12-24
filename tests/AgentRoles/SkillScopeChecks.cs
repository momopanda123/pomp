using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Features;

/// <summary>The engine's catalog names omp's own skills without a path: the host tells project from global by the folder the name is in.</summary>
internal static class SkillScopeChecks
{
    private static void Skill(string folder, string name) =>
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(folder).FullName, "SKILL.md"), $"---\nname: {name}\ndescription: Fixture\n---\nBody\n");

    internal static void Run(string sandbox)
    {
        var home = Directory.CreateDirectory(Path.Combine(sandbox, "home")).FullName;
        var above = Path.Combine(home, "work");
        var repository = Path.Combine(above, "repository");
        var workspace = Directory.CreateDirectory(Path.Combine(repository, "src", "app")).FullName;
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var agent = Path.Combine(home, ".omp", "agent");
        Skill(Path.Combine(workspace, ".omp", "skills", "folder-name"), "declared-name");
        Skill(Path.Combine(repository, ".omp", "skills", "shared"), "shared");
        Skill(Path.Combine(agent, "skills", "shared"), "shared");
        Skill(Path.Combine(agent, "skills", "personal"), "personal");
        Skill(Path.Combine(agent, "skills", "switched-off"), "switched-off");
        Skill(Path.Combine(agent, "managed-skills", "learned"), "learned");
        // omp reads neither a folder above the repository nor the home folder as a project.
        Skill(Path.Combine(above, ".omp", "skills", "above"), "above");
        Skill(Path.Combine(home, ".omp", "skills", "decoy"), "decoy");
        Skill(Path.Combine(workspace, ".pomp", "skills", "mine"), "mine");
        Directory.CreateDirectory(Path.Combine(agent, "skills", "empty"));

        var commands = new JArray(new[] { "declared-name", "shared", "personal", "learned", "above", "decoy", "plugin:tool", "empty" }
            .Select(name => new JObject { ["name"] = "skill:" + name, ["description"] = "Fixture" }));
        var off = new HashSet<string>(StringComparer.Ordinal) { "switched-off", "gone" };

        string Rows(string? agentDirectory) => string.Join(", ", new SkillCatalog(workspace, home).View(commands, switchedOff: off, ompAgentDirectory: agentDirectory).Skills
            .Select(s => s.Name + "=" + s.Source + "/" + (s.Scope ?? "-")));
        void Expect(string? agentDirectory, string expected)
        {
            var actual = Rows(agentDirectory);
            if (actual != expected) throw new InvalidOperationException("Skill scopes:\n  expected " + expected + "\n  actual   " + actual);
        }

        Expect(agent, "above=omp/-, declared-name=omp/project, decoy=omp/-, empty=omp/-, gone=omp/-, learned=omp/user, mine=project/-, " +
            "personal=omp/user, plugin:tool=omp/-, shared=omp/project, switched-off=omp/user");
        // An agent folder that cannot be resolved leaves only the project folders.
        Expect(null, "above=omp/-, declared-name=omp/project, decoy=omp/-, empty=omp/-, gone=omp/-, learned=omp/-, mine=project/-, " +
            "personal=omp/-, plugin:tool=omp/-, shared=omp/project, switched-off=omp/-");
        Console.WriteLine("PASS: omp skill scopes by folder, declared names, precedence, switched-off rows and unknown origins.");
    }
}
