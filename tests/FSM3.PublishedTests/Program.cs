using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Security.Cryptography;
using System.Text;

if (args.Length == 0) throw new ArgumentException("Supply a published launcher executable.");
string original = Path.GetFullPath(args[0]);
string sandbox = Path.GetFullPath(Path.Combine(".check", "published-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(sandbox);
string exe = Path.Combine(sandbox, "FSM3.10.exe");
File.Copy(original, exe);
File.WriteAllText(Path.Combine(sandbox, "FSM3.portable"), "");
Directory.CreateDirectory(Path.Combine(sandbox, ".minecraft", "versions"));
if (args.Contains("--warning"))
{
    var version = Directory.CreateDirectory(Path.Combine(sandbox, ".minecraft", "versions", "CheckOnly"));
    File.WriteAllText(Path.Combine(version.FullName, "CheckOnly.json"), """{"id":"CheckOnly"}""");
}
var config = Path.Combine(sandbox, "FSM", "settings.json");
if (args.Contains("--block-runtime-cache"))
{
    Directory.CreateDirectory(Path.GetDirectoryName(config)!);
    File.WriteAllText(Path.Combine(sandbox, "FSM", "Runtime"), "blocked in this test");
}
var alternate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "FSM3", "Portable-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((sandbox + Path.DirectorySeparatorChar).ToUpperInvariant())))[..16]);
bool blocked = args.Contains("--read-only");
if (blocked) Directory.CreateDirectory(config);
var nearby = Path.Combine(sandbox, "FSM", "Users");
var allBlocked = args.Contains("--session-only");
if (allBlocked)
{
    Directory.CreateDirectory(config);
    File.WriteAllText(nearby, "blocked for test");
    Directory.CreateDirectory(Path.Combine(alternate, "settings.json"));
}
const string player = "FsmCheck_718";
Console.WriteLine($"Testing {FileVersionInfo.GetVersionInfo(original).FileVersion} {sandbox}");
try
{
    for (int i = 0; i < 2; i++)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = sandbox, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardError = true, CreateNoWindow = true
        };
        if (args.Contains("--isolated-runtime")) start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(sandbox, "runtime");
        using var app = Process.Start(start)!;
        var error = app.StandardError.ReadToEndAsync();
        try
        {
            var watch = Stopwatch.StartNew();
            while (app.MainWindowHandle == IntPtr.Zero && !app.HasExited && watch.ElapsedMilliseconds < 16000)
            { Thread.Sleep(80); app.Refresh(); }
            if (app.HasExited) throw new Exception($"Early exit 0x{app.ExitCode:X8}, {error.Result}");
            if (app.MainWindowHandle == IntPtr.Zero) throw new Exception("No launcher window");
            var root = AutomationElement.FromHandle(app.MainWindowHandle);
            AutomationElement Element(string id)
            {
                var since = Stopwatch.StartNew();
                var query = new PropertyCondition(AutomationElement.AutomationIdProperty, id);
                do
                {
                    var element = root.FindFirst(TreeScope.Descendants, query);
                    if (element != null && element.Current.IsEnabled) return element;
                    Thread.Sleep(50);
                } while (since.ElapsedMilliseconds < 3800);
                throw new Exception($"Missing control {id}. Main window title {app.MainWindowTitle}");
            }
            void Click(string id)
            {
                ((InvokePattern)Element(id).GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                Thread.Sleep(130);
            }
            var name = (ValuePattern)Element("OfflineName").GetCurrentPattern(ValuePattern.Pattern);
            Console.WriteLine($"Run {i+1}, ready in {watch.ElapsedMilliseconds}ms");
            if (i == 0) name.SetValue(player);
            else if (!allBlocked && name.Current.Value != player) throw new Exception("Player did not persist");
            var tabs = Element("IDTab").FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            if (tabs.Count != 3) throw new Exception("Three sign-in methods expected");
            if (args.Contains("--warning"))
            {
                Click("MaximizeButton");
                if (Element("MaximizeButton").Current.Name != "还原") throw new Exception("Maximize failed");
                Click("MaximizeButton");
                if (Element("MaximizeButton").Current.Name != "最大化") throw new Exception("Restore failed");
                ((SelectionItemPattern)tabs[0].GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                Click("StartGame");
                var warning = Element("Warning");
                if (!warning.Current.Name.Contains("微软账号") || !Element("CloseButton").Current.IsEnabled)
                    throw new Exception("Missing non-modal sign-in warning");
                if (i == 0)
                {
                    Click("Warning");
                    Element("Lines");
                    Click("NavGame");
                }
                Console.WriteLine("PASS maximize, restore, non-modal sign-in error and enabled window controls");
            }
            foreach (int tab in new[] { 0, 2, 1, 0, 1 })
            {
                ((SelectionItemPattern)tabs[tab].GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                Thread.Sleep(60);
            }
            if (args.Contains("--catalog") && i == 0)
            {
                // Exercise the bundled executable with an empty instance, without installing anything.
                Click("NavDownload");
                Click("NavGame");
                Click("NavDownload");
                ValuePattern Field(string id) => (ValuePattern)Element(id).GetCurrentPattern(ValuePattern.Pattern);
                void WaitUntil(Func<bool> ready, string status)
                {
                    var timeout = Stopwatch.StartNew();
                    do
                    {
                        if (ready()) return;
                        Thread.Sleep(130);
                    } while (timeout.Elapsed < TimeSpan.FromSeconds(45));
                    var info = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, status));
                    throw new Exception($"Timed out at {status}. {info?.Current.Name}");
                }
                var query = Field("Query");
                query.SetValue("1.21.1");
                WaitUntil(() =>
                {
                    var box = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "InstanceName"));
                    return box != null && box.Current.IsEnabled && ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == "1.21.1";
                }, "CatalogStatus");
                var instance = Field("InstanceName");
                instance.SetValue("Workshop");
                query.SetValue("no-such-game-version");
                var install = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "Install"));
                if (install == null || install.Current.IsEnabled) throw new Exception("Install still enabled on empty filter");
                query.SetValue("1.21.1");
                Element("Install");
                if (instance.Current.Value != "Workshop") throw new Exception("Custom name lost after filtering");
                Console.WriteLine("PASS live catalog, interrupted navigation, exact match and custom version name");
                var sections = Element("Tabs").FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
                ((SelectionItemPattern)sections[1].GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                var search = Field("Search");
                foreach (string provider in new[] { "Modrinth", "CurseForge" })
                {
                    if (provider == "CurseForge")
                    {
                        var combo = Element("ProviderBox");
                        ((ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
                        var option = combo.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, provider));
                        ((SelectionItemPattern)option.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                        ((ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Collapse();
                        if (Element("SourceLabel").Current.Name != provider + " · 在线资源") throw new Exception("Wrong resource provider");
                    }
                    search.SetValue("Sodium");
                    var submit = root.FindFirst(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.NameProperty, "搜索"),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));
                    ((InvokePattern)submit.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    var list = Element("Hits");
                    var items = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem);
                    WaitUntil(() => list.FindFirst(TreeScope.Children, items) != null, "SearchNote");
                    var results = list.FindAll(TreeScope.Children, items);
                    ((SelectionItemPattern)results[0].GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                    Element("GetFile");
                    Console.WriteLine($"PASS {provider} search, {results.Count} hits and enabled file picker");
                }
                Click("NavGame");
            }
            foreach (var id in new[] { "MenuToggle", "MenuToggle", "NavSettings", "ThemeLink", "NavMore", "NavVersions", "NavGame",
                         "ThemeLink", "NavSettings", "NavMore", "NavGame", "NavSettings" }) Click(id);
            Thread.Sleep(400);
            if (i == 0) Click("CloseButton");
            else if (!app.CloseMainWindow()) throw new Exception("Could not request system close");
            if (!app.WaitForExit(4500)) throw new Exception("Could not close");
            if (args.Contains("--repair-runtime"))
            {
                string runtime = Path.Combine(sandbox, "FSM", "Runtime");
                if (!Directory.Exists(runtime)) throw new Exception("No runtime cache created for repair test");
                if (Directory.Exists(runtime))
                {
                    string copy = Directory.EnumerateFiles(runtime, "PenImc_cor3.dll", SearchOption.AllDirectories).Single();
                    if (i == 0) File.WriteAllText(copy, "incomplete test cache");
                    else if (new FileInfo(copy).Length < 10000) throw new Exception("Damaged runtime cache not repaired");
                }
            }
            if (app.ExitCode != 0) throw new Exception($"Exit code {app.ExitCode}, {error.Result}");
            bool local = Directory.Exists(nearby) && Directory.EnumerateFiles(nearby, "settings.json", SearchOption.AllDirectories).Any();
            bool secondary = File.Exists(Path.Combine(alternate, "settings.json"));
            if (!allBlocked && !(blocked ? local || secondary : File.Exists(config))) throw new Exception("Missing saved configuration.");
            if (allBlocked && (File.Exists(config) || local || secondary)) throw new Exception("Unexpected save in read-only case");
            Console.WriteLine($"Primary={File.Exists(config)} AppData={secondary} UserFolder={local}");
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }
    Console.WriteLine($"PASS published EXE, sign-in tabs, navigation, theme, title bar close and system close. Read-only={blocked} Session-only={allBlocked}");
}
catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
finally
{
    if (blocked && File.Exists(Path.Combine(alternate, "settings.json"))) File.Delete(Path.Combine(alternate, "settings.json"));
    if (allBlocked && Directory.Exists(Path.Combine(alternate, "settings.json"))) Directory.Delete(Path.Combine(alternate, "settings.json"));
    if ((blocked || allBlocked) && Directory.Exists(alternate) && !Directory.EnumerateFileSystemEntries(alternate).Any()) Directory.Delete(alternate);
    File.Delete(exe);
}
return 0;
