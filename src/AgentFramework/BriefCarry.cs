using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// A Magic Wand rework rewrites ONE part. When the architect's note also changes what another part defines
    /// ("make the overhang 18 inches" given on the walls part; the roof is a later part), the server names those
    /// parts (<c>alsoAffects</c> on the reworked part) and the panel keeps the note for each of them, so the same
    /// note is offered when that part is loaded. Without this the reworked part said the change was carried forward
    /// while the other parts' files still held the old value (Eric, Revit test 2026-12-03).
    /// Pure: no UI, no I/O. Part numbers are 1-based, as the user sees them.
    /// </summary>
    internal static class BriefCarry
    {
        /// <summary>The other parts the server says the note changes: 1..total, never the reworked part, ascending, no repeats.</summary>
        internal static List<int> ParseAlsoAffects(JToken reworkedPart, int index, int total)
        {
            var result = new List<int>();
            try
            {
                if (!(reworkedPart?["alsoAffects"] is JArray arr)) return result;
                foreach (var t in arr)
                {
                    if (t == null || t.Type != JTokenType.Integer) continue;
                    var n = t.Value<int>();
                    if (n >= 1 && n <= total && n != index && !result.Contains(n)) result.Add(n);
                }
                result.Sort();
            }
            catch { result.Clear(); }
            return result;
        }

        /// <summary>Adds a note to what is already waiting for a part; the same note is not kept twice.</summary>
        internal static string Merge(string waiting, string note)
        {
            note = (note ?? "").Trim();
            waiting = (waiting ?? "").Trim();
            if (note.Length == 0) return waiting;
            if (waiting.Length == 0) return note;
            foreach (var line in waiting.Split('\n'))
                if (string.Equals(line.Trim(), note, StringComparison.OrdinalIgnoreCase)) return waiting;
            return waiting + "\n" + note;
        }

        /// <summary>"Part 2", "Parts 2 and 4", "Parts 2, 3 and 4".</summary>
        internal static string PartList(IList<int> parts)
        {
            if (parts == null || parts.Count == 0) return "";
            if (parts.Count == 1) return "Part " + parts[0];
            return "Parts " + string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[parts.Count - 1];
        }

        /// <summary>
        /// What the chat says after a rework whose note reaches other parts. Later parts get the note offered when
        /// they are loaded; earlier parts are behind the user, so their files are named. Null when nothing else changes.
        /// </summary>
        internal static string AfterReworkText(int index, IList<int> alsoAffects)
        {
            if (alsoAffects == null || alsoAffects.Count == 0) return null;
            var later = alsoAffects.Where(n => n > index).ToList();
            var earlier = alsoAffects.Where(n => n < index).ToList();
            var all = PartList(alsoAffects.ToList());
            var text = $"This note also changes {all}, which {(alsoAffects.Count == 1 ? "was" : "were")} not rewritten. ";
            if (later.Count > 0)
                text += $"When {PartList(later)} {(later.Count == 1 ? "is" : "are each")} loaded, click **Rework part…** before you press Send; the note will be filled in for you. ";
            if (earlier.Count > 0)
                text += $"{PartList(earlier)} {(earlier.Count == 1 ? "is" : "are")} behind this one: edit {(earlier.Count == 1 ? "its file" : "their files")} in the Briefs folder, or tell Banana Chat what to change in the model.";
            return text.Trim();
        }

        /// <summary>What the chat says when a part with a waiting note is loaded.</summary>
        internal static string OnLoadText(int index, int total, string waiting)
        {
            waiting = (waiting ?? "").Trim();
            if (waiting.Length == 0) return null;
            var shown = waiting.Replace("\r", "").Replace("\n", " / ");
            if (shown.Length > 300) shown = shown.Substring(0, 300) + "…";
            return $"An earlier rework note also changes Part {index} of {total}, and this part still has the old text: \"{shown}\". " +
                   "Click **Rework part…** before you press Send; the note is filled in for you.";
        }
    }
}
