using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Serilog;
using RevitMCPBridge2026.AgentFramework;

namespace RevitMCPBridge.Commands
{
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class StartServerCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            RibbonTelemetry.Click("StartMCPServer");
            try
            {
                var server = RevitMCPBridgeApp.GetServer();
                
                if (server == null)
                {
                    server = new MCPServer();
                    RevitMCPBridgeApp.SetServer(server);
                }
                
                if (server.IsRunning)
                {
                    TaskDialog.Show("Start Server", "Banana Chat MCP server is already running.");
                    return Result.Succeeded;
                }

                server.Start();

                // Refresh the session (token + firm AI-governance policy) so a
                // Stop/Start cycle picks up policy changes — users reasonably
                // expect "restart the server" to apply new settings (§11 polish).
                var bmKey = RevitMCPBridge.AgentFramework.SessionTokenManager.ApiKey
                            ?? RevitMCPBridge.AgentFramework.SessionTokenManager.ReadBimMonkeyApiKey();
                if (!string.IsNullOrEmpty(bmKey))
                {
                    RevitMCPBridge.AgentFramework.SessionTokenManager.Stop();
                    RevitMCPBridge.AgentFramework.SessionTokenManager.Start(bmKey);
                }

                var dialog = new TaskDialog("Start Server");
                dialog.MainContent = "BIM Monkey MCP server starting. The server restarts automatically when you open a new project.";
#if BM_CONNECT
                // Without a key every assistant request is refused, so say what to do instead of "starting".
                if (string.IsNullOrEmpty(bmKey)) dialog.MainContent = RevitMCPBridge2026.Connect.SignInCommand.SignInFirst;
                // While this message is open Revit cannot answer the assistant: requests wait until it is closed
                // (seen 2026-12-09, three reads queued for up to three minutes behind it). Say so.
                else dialog.MainContent = "The assistant connection is on. Close this message, then ask your assistant about the model.\n\n" +
                                          "Your assistant can read the model only while Revit is free: it waits whenever a Revit dialog like this one is open.";
#endif
                dialog.MainIcon = TaskDialogIcon.TaskDialogIconInformation;
                dialog.Show();
                
                Log.Information("MCP Server started via UI command");
                
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to start MCP Server");
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
    
    public class ServerStoppedAvailability : IExternalCommandAvailability
    {
        public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories)
        {
            var server = RevitMCPBridgeApp.GetServer();
            return server == null || !server.IsRunning;
        }
    }
}