namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// The two requests behind the Project Template ribbon button. Pure text, no Revit types, so the
    /// tests can hold the safety rules in place: work on a copy, change nothing in the first phase,
    /// and never delete, purge or rename before the user has seen the list and said yes.
    /// </summary>
    internal static class TemplatePrompt
    {
        public const string BuildMode = "build";
        public const string ImproveMode = "improve";

        /// <summary>First run: turn a copy of a finished project into the office template.</summary>
        public const string Build = @"GET STARTED: Turn my best project into my office template

You're working in my open Revit model, my last best project. Turn a COPY of it into the most complete project template you can for the kind of work it represents.

Rules
- First confirm we are in a detached copy with a new file name. If we are in the original or a live central model, stop and tell me how to make the copy.
- Never delete, purge or rename anything until you've shown me the list and I say yes.
- Work one phase at a time. Save after each one. Report every item as DONE, NOT DONE (with the reason) or NEEDS MY CALL.
- If you're not sure something is reusable, keep it and flag it.
- If you could not read a category, or only read part of it, say so by name. Never leave it out silently.

Phase 1: Take inventory (change nothing)
List what's here: view templates, filters, families and types, wall, floor, roof and ceiling assemblies, detail views, drafting views, legends, schedules, general notes, keynotes, text and dimension styles, line styles, fill patterns, materials, title blocks, sheets, project and shared parameters, levels, grids, links, imports and warnings.

Phase 2: Sort it
Put everything into three lists:
KEEP: reusable details, notes, assemblies, families, view templates, schedules and standards.
REMOVE: anything specific to this project, including model geometry, rooms, addresses, owner and consultant names, permit numbers, dates, revisions, links, imported CAD and working or duplicate views.
REVIEW: code notes, energy values, jurisdiction items, product callouts and anything that may be outdated.
Show me the lists and wait.

Phase 3: Audit
Check for duplicate families, types and styles, inconsistent naming, views with no view template, notes that contradict assemblies or schedules, details that reference things that no longer exist, blank or wrong type data, in-place families, oversized families and open warnings. Recommend a fix for each.

Phase 4: Clean and purge
After I approve, remove the REMOVE items, apply the approved fixes, then purge unused items. Do not purge families, types, view templates or details on my KEEP list just because nothing is placed. Tell me what was removed, with counts.

Phase 5: Set up the template
Leave a clean starting file: standard levels and views, a sheet set with title blocks and placeholder project information, view templates assigned, and a short ""Start Here"" drafting view explaining how to use it. Save it as a Revit template (.rte). If you can't, tell me the exact clicks.

Phase 6: Report
Give me a before and after summary, everything still needing my review, and the 3 improvements that would make the biggest difference to this template. For each, say why it matters and offer to do it.

Start with Phase 1.";

        /// <summary>Later runs: the template is open and the office has taught BIM Monkey more since.</summary>
        public const string Improve = @"TEMPLATE CHECK-UP: Improve the office template I already have

You're working in my open Revit file, my office project template (or a new project started from it). Since it was made I have uploaded more drawings and corrected you more. Use everything you now know about how my office draws to find what this template is still missing.

Rules
- Never delete, purge or rename anything until you've shown me the list and I say yes.
- Work one phase at a time. Report every item as DONE, NOT DONE (with the reason) or NEEDS MY CALL.
- If you're not sure something should change, leave it and flag it.
- If you could not read a category, or only read part of it, say so by name. Never leave it out silently.

Phase 1: Compare (change nothing)
Take inventory of the template: view templates, filters, families and types, assemblies, details, legends, schedules, general notes, keynotes, text and dimension styles, line styles, fill patterns, title blocks, sheets and parameters. Then compare it with my office standards as you know them now, including my saved corrections. List what is missing, what is out of date and what contradicts a standard.

Phase 2: Recommend
Give me the 3 improvements that would make the biggest difference to this template now. They must be new, not ones already in the file. For each, say why it matters, what you would change and what you would leave alone. Wait for my answer.

Phase 3: Apply
Do only the improvements I approve. Save after each one. If the file is a template (.rte), tell me the exact clicks to save it as a template if you can't.

Phase 4: Report
Give me a short summary of what changed and what still needs my review.

Start with Phase 1.";

        /// <summary>The line Banana Chat shows above the filled-in request.</summary>
        public const string Note = "Project Template: the request is in the box below. Read it, change anything you like, then press Send. " +
            "It works one phase at a time and shows you a list before it removes anything.";

        public static string For(string mode) => mode == ImproveMode ? Improve : Build;
    }
}
