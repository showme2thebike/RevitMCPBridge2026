using System;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// What the firm has taught BIM Monkey so far, as reported by GET /api/plugin/onboarding-state.
    /// </summary>
    public sealed class OnboardingState
    {
        public string FirmName { get; set; }
        public int Uploads { get; set; }            // finished set uploads
        public int StandardsChars { get; set; }     // length of the synthesized standards doc (0 = not synthesized)
        public int Corrections { get; set; }        // corrections stored for the firm (banana_corrections)
        public int Rules { get; set; }              // standards ledger rules, when the ledger engine is on
        public int Runs { get; set; }               // completed Banana Chat runs, all time
    }

    /// <summary>A one-click first request on the onboarding card.</summary>
    public sealed class StarterTask
    {
        public StarterTask(string id, string label, string prompt) { Id = id; Label = label; Prompt = prompt; }
        public string Id { get; }       // telemetry
        public string Label { get; }    // button text
        public string Prompt { get; }   // what is sent
    }

    public enum OnboardingStage
    {
        Unknown = 0,       // state not fetched (offline, no key)
        NoUploads,         // nothing to learn from yet
        NotSynthesized,    // sets uploaded, Synthesize never clicked
        NoCorrections,     // standards exist, the firm has never corrected a result
        Learning,          // at least one correction stored
    }

    /// <summary>
    /// Pure rules for the first-open card and the stage nudges (Eric 2026-11-23). Bill (firm 66) uploaded two sets on day one,
    /// synthesized on day 4, then ran 77 tasks over 17 days without a single correction being stored, because nothing in the
    /// product ever said that correcting it is how it learns. The card says so until the firm's first correction; the nudges
    /// say what the next step is for the state the firm is actually in. Never names another firm (2026-11-23: no cross-firm
    /// numbers in a customer's product).
    /// </summary>
    public static class OnboardingNudge
    {
        /// <summary>Runs after which a firm with standards but no corrections is asked whether everything was right.</summary>
        public const int NoCorrectionRunThreshold = 10;

        public static OnboardingStage StageOf(OnboardingState s)
        {
            if (s == null) return OnboardingStage.Unknown;
            if (s.Corrections > 0 || s.Rules > 0) return OnboardingStage.Learning;
            if (s.Uploads <= 0 && s.StandardsChars <= 0) return OnboardingStage.NoUploads;
            if (s.StandardsChars <= 0) return OnboardingStage.NotSynthesized;
            return OnboardingStage.NoCorrections;
        }

        /// <summary>The card shown above the input until the firm has its first correction. Null when nothing should show.</summary>
        public static string CardText(OnboardingState s)
        {
            var stage = StageOf(s);
            if (stage == OnboardingStage.Unknown || stage == OnboardingStage.Learning) return null;
            var count = s.Rules > 0 ? s.Rules : s.Corrections;
            return "This gets better the more you correct it.\n" +
                   "Every time you tell it \"no, we do it this way,\" that becomes a rule for your firm. It stays. Next time it drafts the way you do.\n" +
                   "Try it: ask for something, then fix one thing in the result.\n" +
                   $"{FirmLabel(s)} has {count} rule{(count == 1 ? "" : "s")} so far.";
        }

        /// <summary>The one-line next step for the firm's state. Null when there is nothing to say.</summary>
        public static string NextStepText(OnboardingState s)
        {
            switch (StageOf(s))
            {
                case OnboardingStage.NoUploads:
                    return "I don't know your standards yet. Upload two finished sets at app.bimmonkey.ai/projects and I'll learn them.";
                case OnboardingStage.NotSynthesized:
                    return "Your sets are in. Click Synthesize on the Standards page at app.bimmonkey.ai so I can use them.";
                default:
                    return null;
            }
        }

        /// <summary>
        /// Shown once a session after the Nth completed run when the firm has standards and still no corrections.
        /// <paramref name="runsThisSession"/> counts runs completed in this panel session.
        /// </summary>
        public static string AfterRunText(OnboardingState s, int runsThisSession)
        {
            if (StageOf(s) != OnboardingStage.NoCorrections) return null;
            if (runsThisSession != NoCorrectionRunThreshold) return null;
            var total = Math.Max(s.Runs, runsThisSession);
            return $"You've run {total} task{(total == 1 ? "" : "s")} and never corrected one. Was everything right? Fix one and I'll remember it.";
        }

        // --- "Was that right?" after a run (Eric 2026-12-02) ---
        // Bill's trial ended with "it usually took more time to tell it what I want, supervise, verify and edit the results
        // than to do the tasks by hand": he never corrected a result, so nothing ever got cheaper to supervise. The card and
        // the tenth-run line describe corrections; this asks for one at the moment the answer is on screen.
        public const string AskText = "Was that right?";
        public const string AskYesLabel = "Yes";
        public const string AskNoLabel = "No, fix it";
        public const string AskYesReply = "Good. When something is off, tell me and I'll keep it as a rule for your firm.";
        /// <summary>Lands in the send box on "No, fix it". Opens with a phrase the correction flow already recognises.</summary>
        public const string FixPrefill = "That's not right. We do it this way: ";

        /// <summary>
        /// Ask on the first, third and sixth completed run of a session, and only until the firm's first correction.
        /// Three asks a session at most: enough to be seen, not a prompt after every answer.
        /// </summary>
        public static bool ShouldAskAfterRun(OnboardingState s, int runsThisSession)
        {
            var stage = StageOf(s);
            if (stage == OnboardingStage.Unknown || stage == OnboardingStage.Learning) return false;
            return runsThisSession == 1 || runsThisSession == 3 || runsThisSession == 6;
        }

        // --- starter tasks on the card (Eric 2026-12-02) ---
        /// <summary>
        /// One-click first requests, shown on the card until the firm's first correction, so nobody has to invent a first
        /// prompt. Every one only reads the model and says so; the standards audit appears once there are standards to audit against.
        /// </summary>
        public static StarterTask[] StarterTasks(OnboardingState s)
        {
            var stage = StageOf(s);
            if (stage == OnboardingStage.Unknown || stage == OnboardingStage.Learning) return new StarterTask[0];
            var tasks = new System.Collections.Generic.List<StarterTask>();
            if (s.StandardsChars > 0)
                tasks.Add(new StarterTask("standards_audit", "Audit against my standards",
                    "Audit this model against my firm standards. List the five biggest mismatches, worst first. Do not change anything."));
            tasks.Add(new StarterTask("room_tags", "Rooms missing a tag",
                "Which rooms in this model are missing a room tag? List them by level. Do not change anything."));
            tasks.Add(new StarterTask("sheet_titles", "Placeholder sheet titles",
                "List every sheet with a placeholder, blank or duplicate title. Do not change anything."));
            tasks.Add(new StarterTask("view_audit", "Audit this view",
                "Audit the active view: untagged doors and windows, missing dimensions, overlapping text. List what you find, worst first. Do not change anything."));
            return tasks.ToArray();
        }

        /// <summary>Shown when a correction is stored this session.</summary>
        public static string KeptText(OnboardingState s, int correctionsNow)
        {
            var n = Math.Max(1, correctionsNow);
            return $"Kept. That's rule {n} for {FirmLabel(s)}.";
        }

        private static string FirmLabel(OnboardingState s)
            => string.IsNullOrWhiteSpace(s?.FirmName) ? "Your firm" : s.FirmName.Trim();
    }
}
