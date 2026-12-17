using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;

namespace Pomp.Features
{
    /// <summary>Workspace-local display order for the combined project and user list. Never used to build model context.</summary>
    internal sealed class KnowledgeDisplayOrder
    {
        internal static readonly WorkspaceJsonFile.Shape Shape = new WorkspaceJsonFile.Shape
        {
            Folder = "knowledge-order", Rows = "items", MaxRows = int.MaxValue, MaxBytes = KnowledgeStore.MaxBytes,
            Fields = new HashSet<string>(StringComparer.Ordinal) { "id" },
            Busy = ("다른 창에서 지식 순서를 바꾸고 있어요.", "The knowledge order is busy in another window."),
            Full = ("지식 순서 파일이 가득 찼어요.", "The knowledge order file is full."),
            Unreadable = ("지식 순서를 읽지 못했어요: ", "The knowledge order could not be read: "),
        };

        private readonly WorkspaceJsonFile preference;

        internal KnowledgeDisplayOrder(string data, string root) => preference = KnowledgeStorageLayout.Order(data, root).Current;

        internal static IReadOnlyList<KnowledgeStore.Knowledge> Apply(JArray? saved, IReadOnlyList<KnowledgeStore.Knowledge> listed) =>
            saved == null || saved.Count == 0 ? listed : Merge(saved, listed);

        // Rebase on the latest preference under its write lease, not on the (possibly filtered or stale) page snapshot.
        internal void Move(KnowledgeStore store, string id, string targetId, bool after) => preference.Mutate(saved =>
        {
            var items = Merge(saved, store.List());
            var source = items.FindIndex(k => k.Id == id);
            var target = items.FindIndex(k => k.Id == targetId);
            if (source < 0 || target < 0 || source == target || items[source].IsCandidate || items[target].IsCandidate)
                throw new InvalidOperationException(PompLanguage.Pick("이 지식은 해당 위치로 옮길 수 없어요.", "The knowledge cannot be moved to that position."));

            var moving = items[source];
            items.RemoveAt(source);
            if (source < target) target--;
            items.Insert(after ? target + 1 : target, moving);
            // A missing id may be in a deferred scope. Refill only visible slots, in their new order.
            var visible = new HashSet<string>(items.Select(item => item.Id), StringComparer.Ordinal);
            var index = 0;
            foreach (var row in saved)
                if (visible.Contains((string)row["id"]!)) row["id"] = items[index++].Id;
            while (index < items.Count) saved.Add(new JObject { ["id"] = items[index++].Id });
            return true;
        });

        private static List<KnowledgeStore.Knowledge> Merge(JArray saved, IReadOnlyList<KnowledgeStore.Knowledge> listed)
        {
            if (saved.Count == 0) return new List<KnowledgeStore.Knowledge>(listed);
            var remaining = listed.ToDictionary(k => k.Id, StringComparer.Ordinal);
            var result = new List<KnowledgeStore.Knowledge>(listed.Count);
            foreach (var row in saved)
            {
                var id = (string)row["id"]!;
                if (!remaining.TryGetValue(id, out var item)) continue;
                result.Add(item);
                remaining.Remove(id);
            }
            if (remaining.Count > 0)
                foreach (var item in listed)
                    if (remaining.ContainsKey(item.Id)) result.Add(item);
            return result;
        }
    }
}
