using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitMCPBridge2026.AgentFramework;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // 2026-12-11: library scripts take inputs. The values a caller gives are written into the script as literals by
    // ScriptParameters and nothing else, so the tests that matter most are the ones showing a value cannot become code.
    public class ScriptParametersTests
    {
        private const string Sample = @"// Tree callouts on a plan view.
// Safe to run again.

// Parameters
string viewName = ""Site Plan"";        // plan view that shows the trees
double noteWidthPaperIn = 1.5;
int viewScale = 8;
bool resizeTrunks = false;            // true redraws each trunk
string[] headers = { ""TREE"", ""DIA; (IN)"" };
double[] colXIn = { 0.0, 1.35 };
// One row per tree.
var trees = new[] {
    new { tag = ""T-1"", x = 0.0, y = -2.5, count = 1, keep = true, note = ""A, B; C"" },
};

var view = new FilteredElementCollector(doc).OfClass(typeof(View)).FirstOrDefault();
int notAParameter = 3;
return viewName;";

        [Fact]
        public void A_script_without_the_block_has_no_inputs_and_comes_back_unchanged()
        {
            const string legacy = "var n = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Count();\nint x = 3;\nreturn n;";
            Assert.Empty(ScriptParameters.Parse(legacy));
            Assert.Equal(legacy, ScriptParameters.Apply(legacy, null, out var e1)); Assert.Null(e1);
            Assert.Equal(legacy, ScriptParameters.Apply(legacy, new JObject(), out var e2)); Assert.Null(e2);
            Assert.Null(ScriptParameters.Apply(legacy, new JObject { ["x"] = 5 }, out var e3));
            Assert.Contains("takes no inputs", e3);
        }

        [Fact]
        public void The_block_ends_where_the_body_begins()
        {
            var specs = ScriptParameters.Parse(Sample);
            Assert.Equal(new[] { "viewName", "noteWidthPaperIn", "viewScale", "resizeTrunks", "headers", "colXIn", "trees" }, specs.Select(s => s.Name).ToArray());
            Assert.Equal(new[] { "string", "double", "int", "bool", "string[]", "double[]", "rows" }, specs.Select(s => s.Type).ToArray());
            Assert.Equal("plan view that shows the trees", specs[0].Comment);
            Assert.Equal(new[] { "tag:string", "x:double", "y:double", "count:int", "keep:bool", "note:string" }, specs[6].Fields.Select(f => f.Name + ":" + f.Type).ToArray());
            Assert.DoesNotContain(specs, s => s.Name == "notAParameter" || s.Name == "view");
        }

        [Fact]
        public void About_is_the_comment_above_the_block()
            => Assert.Equal("Tree callouts on a plan view. Safe to run again.", ScriptParameters.About(Sample));

        [Fact]
        public void Values_replace_defaults_and_everything_else_is_untouched()
        {
            var v = JObject.Parse(@"{ ""viewName"": ""A1 - Site"", ""viewScale"": 16, ""resizeTrunks"": true, ""noteWidthPaperIn"": 2,
                ""headers"": [""A"",""B"",""C""], ""colXIn"": [0, 2.25],
                ""trees"": [ { ""tag"": ""ST-1"", ""x"": 54.4, ""y"": 18 }, { ""tag"": ""ST-2"", ""x"": 87.4, ""y"": 18.1, ""count"": 4, ""keep"": false, ""note"": ""x"" } ] }");
            var code = ScriptParameters.Apply(Sample, v, out var err);
            Assert.Null(err);
            Assert.Contains("string viewName = \"A1 - Site\";        // plan view that shows the trees", code);
            Assert.Contains("double noteWidthPaperIn = 2.0;", code);
            Assert.Contains("int viewScale = 16;", code);
            Assert.Contains("bool resizeTrunks = true;", code);
            Assert.Contains("string[] headers = new string[] { \"A\", \"B\", \"C\" };", code);
            Assert.Contains("double[] colXIn = new double[] { 0.0, 2.25 };", code);
            Assert.Contains("new { tag = \"ST-1\", x = 54.4, y = 18.0, count = 1, keep = true, note = \"A, B; C\" },", code);   // fields left out keep the default
            Assert.Contains("new { tag = \"ST-2\", x = 87.4, y = 18.1, count = 4, keep = false, note = \"x\" },", code);
            Assert.EndsWith(Sample.Substring(Sample.IndexOf("var view = ")), code);           // the body is byte for byte the stored one
            Assert.StartsWith(Sample.Substring(0, Sample.IndexOf("string viewName")), code);
            // applying to the result again finds the same inputs: the output is still a well-formed block
            Assert.Equal(7, ScriptParameters.Parse(code).Count);
        }

        [Fact]
        public void Inputs_left_out_keep_the_stored_default()
        {
            var code = ScriptParameters.Apply(Sample, new JObject { ["viewScale"] = 4 }, out var err);
            Assert.Null(err);
            Assert.Equal(Sample.Replace("int viewScale = 8;", "int viewScale = 4;"), code);
        }

        [Theory]
        [InlineData("\"; System.IO.File.Delete(\"x\"); //")]
        [InlineData("a\\\" + System.Environment.Exit(0) + \"")]
        [InlineData("line1\nline2\r\n*/ } } class X { /*")]
        [InlineData("\u2028 uni \u00e9 \0 end")]
        [InlineData("{0} $\"{doc}\" @\"\"")]
        public void A_text_value_can_never_become_code(string hostile)
        {
            var code = ScriptParameters.Apply(Sample, new JObject { ["viewName"] = hostile, ["trees"] = new JArray(new JObject { ["tag"] = hostile }) }, out var err);
            Assert.Null(err);
            // The literal holds only printable ASCII, and every quote and backslash in it is escaped, so it ends where we end it.
            var lit = ScriptParameters.Quote(hostile);
            Assert.Contains("string viewName = " + lit + ";", code);
            Assert.All(lit, c => Assert.InRange(c, ' ', '~'));
            var inner = lit.Substring(1, lit.Length - 2);
            for (int i = 0; i < inner.Length; i++) { if (inner[i] == '\\') { i++; continue; } Assert.NotEqual('"', inner[i]); }
            // and the script still parses to the same seven inputs with the same body
            Assert.Equal(7, ScriptParameters.Parse(code).Count);
            Assert.EndsWith(Sample.Substring(Sample.IndexOf("var view = ")), code);
        }

        [Theory]
        [InlineData(@"{ ""viewScale"": ""8; doc.Delete(null)"" }", "whole number")]
        [InlineData(@"{ ""viewScale"": 8.5 }", "whole number")]
        [InlineData(@"{ ""noteWidthPaperIn"": ""1.5"" }", "expected a number")]
        [InlineData(@"{ ""resizeTrunks"": ""true"" }", "true or false")]
        [InlineData(@"{ ""viewName"": { ""a"": 1 } }", "expected text")]
        [InlineData(@"{ ""headers"": ""A"" }", "list of string")]
        [InlineData(@"{ ""colXIn"": [1, ""x""] }", "expected a number")]
        [InlineData(@"{ ""trees"": [] }", "at least one row")]
        [InlineData(@"{ ""trees"": [ 5 ] }", "each row must be an object")]
        [InlineData(@"{ ""trees"": [ { ""tagg"": ""T"" } ] }", "no field named 'tagg'")]
        [InlineData(@"{ ""trees"": [ { ""x"": ""0"" } ] }", "field 'x'")]
        [InlineData(@"{ ""sheet"": ""A1"" }", "Unknown input sheet")]
        public void A_wrong_value_is_refused_with_a_message_that_says_what_to_send(string json, string expect)
        {
            Assert.Null(ScriptParameters.Apply(Sample, JObject.Parse(json), out var err));
            Assert.Contains(expect, err);
        }

        [Fact]
        public void The_unknown_input_message_lists_what_the_script_takes()
        {
            ScriptParameters.Apply(Sample, new JObject { ["nope"] = 1 }, out var err);
            Assert.Contains("viewName (string)", err);
            Assert.Contains("trees (rows of tag string, x double", err);
        }

        [Theory]
        [InlineData("// Parameters\nint a = 1, b = 2;\nreturn a;")]                       // two names in one statement
        [InlineData("// Parameters\nvar v = doc.ActiveView;\nint a = 1;\nreturn a;")]      // the body starts at once
        [InlineData("// Parameters\nvar rows = new[] { new { id = new ElementId(5) } };\nreturn 1;")]   // a row that is not plain values
        [InlineData("// Parameters\nstring s = \"unterminated\nreturn 1")]
        [InlineData("//Parameters of the wall\nint a = 1;\nreturn a;")]                    // a comment that merely starts with the word
        public void Anything_that_is_not_a_plain_declaration_is_not_an_input(string code)
            => Assert.Empty(ScriptParameters.Parse(code));

        [Fact]
        public void Semicolons_braces_and_slashes_inside_text_do_not_end_a_declaration()
        {
            const string code = "// Parameters\nstring a = \"x; } // not a comment\";\nstring b = @\"c:\\dir\\\"\"q\"\";\"; // note\nint c = 2;\nreturn a;";
            var specs = ScriptParameters.Parse(code);
            Assert.Equal(new[] { "a", "b", "c" }, specs.Select(s => s.Name).ToArray());
            Assert.Equal("\"x; } // not a comment\"", specs[0].Default);
            Assert.Equal("note", specs[1].Comment);
        }

        [Fact]
        public void Describe_gives_the_chat_names_types_defaults_and_notes()
        {
            var d = ScriptParameters.Describe(Sample);
            Assert.Equal(7, d.Count);
            Assert.Equal("viewName", (string)d[0]["name"]); Assert.Equal("\"Site Plan\"", (string)d[0]["default"]); Assert.Equal("plan view that shows the trees", (string)d[0]["note"]);
            Assert.Equal("rows", (string)d[6]["type"]); Assert.Equal(6, ((JArray)d[6]["fields"]).Count); Assert.Null(d[6]["default"]);
            Assert.Equal("One row per tree.", (string)d[6]["note"]);          // the comment above a declaration stands in when the line has none
            Assert.Null(d[1]["note"]);
        }

        [Fact]
        public void An_empty_library_adds_nothing_to_the_prompt()
        {
            Assert.Equal("", ScriptParameters.BuildIndex(null));
            Assert.Equal("", ScriptParameters.BuildIndex(JObject.Parse(@"{ ""scripts"": [], ""platformScripts"": [] }")));
            Assert.Equal("", ScriptParameters.PromptBlock(""));
            Assert.Equal("", ScriptParameters.PromptBlock(null));
        }

        [Fact]
        public void The_index_is_one_line_per_script_firm_first_and_capped()
        {
            var list = JObject.Parse(@"{ ""scripts"": [
                    { ""id"": ""a1"", ""name"": ""Wall  Counter"", ""description"": ""Counts\nwalls."", ""status"": ""active"" },
                    { ""id"": ""a2"", ""name"": ""Just saved"", ""status"": ""draft"" },
                    { ""id"": """", ""name"": ""No id"" } ],
                ""platformScripts"": [ { ""id"": ""p1"", ""name"": ""Tree schedule"", ""description"": ""Draws a tree schedule."", ""status"": ""active"" } ] }");
            Assert.Equal("- a1 | Wall Counter: Counts walls.\n- a2 | Just saved\n- p1 | Tree schedule: Draws a tree schedule.", ScriptParameters.BuildIndex(list));   // a draft is the firm's own and runs
            var many = new JObject { ["scripts"] = new JArray(Enumerable.Range(0, 100).Select(i => new JObject { ["id"] = "s" + i, ["name"] = "N" + i })) };
            Assert.Equal(40, ScriptParameters.BuildIndex(many).Split('\n').Length);
            var block = ScriptParameters.PromptBlock(ScriptParameters.BuildIndex(list));
            Assert.Contains("runSavedScript", block); Assert.Contains("\"inputs\"", block); Assert.Contains("write your own script", block);
        }

        [Fact]
        public void A_run_is_tied_to_its_preview_by_script_and_inputs_whatever_order_they_were_typed_in()
        {
            var a = JObject.Parse(@"{ ""viewName"": ""Site"", ""n"": 2, ""rows"": [ { ""x"": 1, ""tag"": ""T"" } ] }");
            var b = JObject.Parse(@"{ ""rows"": [ { ""tag"": ""T"", ""x"": 1.0 } ], ""n"": 2.0, ""viewName"": ""Site"" }");
            Assert.Equal(ScriptParameters.RunKey("s1", a), ScriptParameters.RunKey("s1", b));
            Assert.NotEqual(ScriptParameters.RunKey("s1", a), ScriptParameters.RunKey("s2", a));                                  // another script
            Assert.NotEqual(ScriptParameters.RunKey("s1", a), ScriptParameters.RunKey("s1", JObject.Parse(@"{ ""viewName"": ""Site2"", ""n"": 2 }")));   // other inputs
            Assert.NotEqual(ScriptParameters.RunKey("s1", a), ScriptParameters.RunKey("s1", null));
            Assert.Equal(ScriptParameters.RunKey("s1", null), ScriptParameters.RunKey("s1", JValue.CreateNull()));
            Assert.NotEqual(ScriptParameters.RunKey("s1", JObject.Parse(@"{ ""a"": [1,2] }")), ScriptParameters.RunKey("s1", JObject.Parse(@"{ ""a"": [2,1] }")));   // list order is data
        }

        [Theory]
        [InlineData(@"{ ""success"": true, ""result"": ""VIEW Site\nFIT: yes - 8 trees found"" }", "yes")]
        [InlineData(@"{ ""success"": true, ""result"": ""fit: NO - this model uses planting families"" }", "no")]
        [InlineData(@"{ ""success"": true, ""result"": ""8 notes created. Benefit: none."" }", null)]
        [InlineData(@"{ ""success"": false, ""error"": ""FIT: no - no view named Site"" }", "no")]
        [InlineData("not json", null)]
        public void A_script_says_whether_the_model_suits_it_on_a_line_of_its_own(string result, string fit)
            => Assert.Equal(fit, ScriptParameters.FitOf(result));

        [Fact]
        public void A_preview_result_can_never_be_read_as_a_finished_run()
        {
            var ok = JObject.Parse(ScriptParameters.MarkPreview(@"{ ""success"": true, ""result"": ""8 notes created"" }", rolledBack: true));
            Assert.True((bool)ok["preview"]); Assert.StartsWith("PREVIEW ONLY. Nothing was changed", (string)ok["note"]); Assert.Contains("again with the same scriptId and inputs", (string)ok["note"]);
            var nofit = JObject.Parse(ScriptParameters.MarkPreview(@"{ ""success"": true, ""result"": ""FIT: no - planting families"" }", true));
            Assert.Contains("Do not apply it", (string)nofit["note"]);
            var failed = JObject.Parse(ScriptParameters.MarkPreview(@"{ ""success"": false, ""error"": ""CS0103"" }", true));
            Assert.Contains("failed in preview", (string)failed["note"]); Assert.False((bool)failed["success"]);
            // If the undo itself did not complete, the result is a failure that says so, whatever the script reported.
            var stuck = JObject.Parse(ScriptParameters.MarkPreview(@"{ ""success"": true, ""result"": ""8 notes created"" }", rolledBack: false));
            Assert.False((bool)stuck["success"]); Assert.Contains("could not be undone", (string)stuck["error"]); Assert.Null(stuck["note"]);
            Assert.False((bool)JObject.Parse(ScriptParameters.MarkPreview("garbage", true))["success"]);
        }

        [Fact]
        public void The_index_carries_when_to_use_a_script_and_when_not_to()
        {
            var list = JObject.Parse(@"{ ""scripts"": [], ""platformScripts"": [ { ""id"": ""c1"", ""name"": ""Tree callouts"", ""description"": ""Notes with leaders."",
                ""use_when"": ""The user wants trees labeled on a plan."", ""not_when"": ""Trees are planting families."" } ] }");
            Assert.Equal("- c1 | Tree callouts: Notes with leaders. USE WHEN: The user wants trees labeled on a plan. NOT WHEN: Trees are planting families.", ScriptParameters.BuildIndex(list));
            var block = ScriptParameters.PromptBlock(ScriptParameters.BuildIndex(list));
            Assert.Contains("preview first", block); Assert.Contains("FIT: no", block);
        }

        [Fact]
        public void The_keep_offer_comes_once_per_task_and_asks_for_a_script_this_class_can_run_with_inputs()
        {
            var k = ScriptParameters.KeepBlock;
            Assert.Contains("replaces the SCRIPT SAVE OFFER rule", k);
            Assert.Contains("Never ask to save after an individual script", k);
            Assert.Contains("offer ONCE", k);
            Assert.Contains("\"// Parameters\"", k);
            Assert.Contains("no literal element ids", k);
            Assert.Contains("\"preview\": true", k);                                     // the proof run never touches the model
            Assert.Contains("Never run it without preview at this step", k);
            var adhoc = JObject.Parse(ScriptParameters.MarkPreview(@"{ ""success"": true, ""result"": ""8 notes"" }", true, ScriptParameters.AdhocPreviewHint));
            Assert.StartsWith("PREVIEW ONLY. Nothing was changed", (string)adhoc["note"]); Assert.DoesNotContain("runSavedScript", (string)adhoc["note"]);
            Assert.All(k, c => Assert.True(c == '\n' || (c >= ' ' && c <= '~')));          // plain ASCII: it rides the cached prompt
            // What it tells the chat to write is exactly the shape Parse understands.
            const string written = "// Adds tree callouts. Use on a site plan.\n\n// Parameters\nstring viewName = \"Site\";\nvar trees = new[] { new { tag = \"T-1\", x = 0.0 }, };\n\nreturn viewName;";
            Assert.Equal(new[] { "viewName", "trees" }, ScriptParameters.Parse(written).Select(s => s.Name).ToArray());
        }

        // Real library scripts: BM_SCRIPT_DIR holds *.cs bodies and *.json inputs of the same name; the filled-in scripts
        // are written to BM_SCRIPT_OUT so they can be compiled against the Revit API outside this test.
        [Fact]
        public void Real_scripts_take_their_inputs_when_a_folder_is_given()
        {
            var dir = Environment.GetEnvironmentVariable("BM_SCRIPT_DIR"); var outDir = Environment.GetEnvironmentVariable("BM_SCRIPT_OUT");
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(outDir)) return;
            Directory.CreateDirectory(outDir);
            foreach (var f in Directory.GetFiles(dir, "*.cs"))
            {
                var code = File.ReadAllText(f);
                Assert.NotEmpty(ScriptParameters.Parse(code));
                var jf = Path.ChangeExtension(f, ".json");
                var filled = ScriptParameters.Apply(code, File.Exists(jf) ? JObject.Parse(File.ReadAllText(jf)) : new JObject(), out var err);
                Assert.True(err == null, Path.GetFileName(f) + ": " + err);
                File.WriteAllText(Path.Combine(outDir, Path.GetFileName(f)), filled);
                File.WriteAllText(Path.Combine(outDir, Path.GetFileNameWithoutExtension(f) + ".describe.json"), ScriptParameters.Describe(code).ToString());
            }
        }
    }
}
