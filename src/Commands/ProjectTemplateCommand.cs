using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCPBridge2026.AgentFramework;
using RevitMCPBridge.AgentFramework;

namespace RevitMCPBridge.Commands
{
    /// <summary>
    /// Project Template: puts a ready-made request into Banana Chat that turns a copy of a finished
    /// project into the office template, or improves a template the office already has. Nothing runs
    /// until the user presses Send.
    /// </summary>
    [Transaction(TransactionMode.ReadOnly)]
    [Regeneration(RegenerationOption.Manual)]
    public class ProjectTemplateCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            RibbonTelemetry.Click("ProjectTemplate");
            try
            {
                var uiApp = commandData.Application;
                var doc = uiApp.ActiveUIDocument?.Document;
                if (doc == null)
                {
                    TaskDialog.Show("Project Template", "Open a Revit model first.\n\nFor a new template, open a copy of your best finished project.");
                    return Result.Cancelled;
                }

                var liveCentral = false;
                try { liveCentral = doc.IsWorkshared && !doc.IsDetached; } catch { }

                var dlg = new TaskDialog("Project Template")
                {
                    MainInstruction = "Build or improve your office project template",
                    MainContent = (liveCentral
                            ? "This model is workshared and not detached. Open a detached copy and save it under a new name before you build a template from it.\n\n"
                            : "")
                        + "Banana Chat gets a ready-made request. Nothing runs until you press Send, and it shows you a list before it removes anything.",
                    CommonButtons = TaskDialogCommonButtons.Cancel,
                    DefaultButton = TaskDialogResult.Cancel,
                };
                dlg.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                    "Build a template from this model",
                    "Use this on a COPY of your best finished project. It takes inventory, sorts what to keep, cleans out the project, and saves a template.");
                dlg.AddCommandLink(TaskDialogCommandLinkId.CommandLink2,
                    "Improve a template I already have",
                    "Use this with your template open, after you have uploaded more drawings or made more corrections. It suggests the next 3 improvements.");

                var choice = dlg.Show();
                string mode;
                if (choice == TaskDialogResult.CommandLink1) mode = TemplatePrompt.BuildMode;
                else if (choice == TaskDialogResult.CommandLink2) mode = TemplatePrompt.ImproveMode;
                else return Result.Cancelled;

                BananaChatDockablePane.Instance?.InitializeUiApp(uiApp);
                uiApp.GetDockablePane(BananaChatDockablePane.PaneId).Show();
                BananaChatDockablePane.Instance?.InitializeUiApp(uiApp);

                var panel = LaunchAgentCommand.GetPanel();
                if (panel == null)
                {
                    TaskDialog.Show("Project Template", "Banana Chat is not available yet. Open it from the ribbon, then try again.");
                    return Result.Failed;
                }

                TelemetryService.Track(SessionTokenManager.ApiKey, "project_template", metadata: new { mode, live_central = liveCentral });
                panel.PrefillPrompt(TemplatePrompt.For(mode), TemplatePrompt.Note);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("Project Template", $"Could not start: {ex.Message}");
                return Result.Failed;
            }
        }
    }
}
