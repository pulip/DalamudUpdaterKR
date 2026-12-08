using AutoUpdaterDotNET;
using Newtonsoft.Json;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using XIVLauncher.Common.Dalamud;

namespace Dalamud.Updater
{
    public partial class FormMain : Form
    {
        // Dalamud packages come from KrDistribUpdater (pulip/dalamud-distrib).
        private const string OTTERHOME = """
            도움이 필요하거나 문제를 보고하려면:
            https://github.com/pulip/DalamudUpdaterKR
            """;

        // private List<string> pidList = new List<string>();
        private bool firstHideHint = true;
        private bool isThreadRunning = true;
        private bool dotnetDownloadFinished = false;
        private bool desktopDownloadFinished = false;
        private Config config;
        private DalamudLoadingOverlay dalamudLoadingOverlay;

        private readonly DirectoryInfo addonDirectory;
        private readonly DirectoryInfo runtimeDirectory;
        private readonly DirectoryInfo xivlauncherDirectory;
        private readonly DirectoryInfo assetDirectory;
        private readonly DirectoryInfo configDirectory;

        private readonly DalamudUpdater dalamudUpdater;

        public string windowsTitle = "Dalamud 업데이터 v" + Assembly.GetExecutingAssembly().GetName().Version;

        private int checkTimes = 0;
        private int injectTimes = 0;
        private bool isCheckingUpdate = false;

        private void CheckUpdate()
        {
            // KR portable build: always start from the local build in
            // addon\Hooks\<version>\ so injection never waits on the network.
            // A newer package from the KR distrib then replaces it in the
            // background once it has been downloaded and verified.
            var hooks = new DirectoryInfo(Path.Combine(this.addonDirectory.FullName, "Hooks"));
            var versionDir = hooks.Exists
                                 ? hooks.GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).FirstOrDefault()
                                 : null;

            if (versionDir is null)
            {
                setStatus("addon\\Hooks\\<version>\\ 에 Dalamud 빌드를 넣어주세요");
            }
            else
            {
                var injector = new FileInfo(Path.Combine(versionDir.FullName, "Dalamud.Injector.exe"));
                if (injector.Exists)
                {
                    this.dalamudUpdater.RunnerOverride = injector;
                    SetDalamudVersion();
                    setStatus("로컬 Dalamud: " + versionDir.Name);
                }
                else
                {
                    setStatus("Dalamud.Injector.exe 가 없습니다: " + versionDir.FullName);
                }
            }

            if (this.config?.AutoUpdate == true)
                StartDistribUpdate();
        }

        private void StartDistribUpdate()
        {
            var localVersion = getVersion();

            Task.Run(async () =>
            {
                // setStatus/SetDalamudVersion need a created window handle; the
                // constructor kicks this off before the form is shown.
                while (!this.IsHandleCreated && !this.IsDisposed)
                    await Task.Delay(100).ConfigureAwait(false);

                if (this.IsDisposed)
                    return;

                try
                {
                    setStatus("KR 업데이트 확인 중...");
                    var updated = await KrDistribUpdater
                                        .EnsureLatestAsync(this.addonDirectory, localVersion, setStatus)
                                        .ConfigureAwait(false);

                    if (updated == null)
                    {
                        setStatus("Dalamud 최신 상태");
                        return;
                    }

                    var injector = new FileInfo(Path.Combine(updated.FullName, "Dalamud.Injector.exe"));
                    if (!injector.Exists)
                        throw new FileNotFoundException("Dalamud.Injector.exe was not extracted.",
                                                        injector.FullName);

                    this.dalamudUpdater.RunnerOverride = injector;
                    SetDalamudVersion();
                    setStatus("KR Dalamud 업데이트 완료: " + updated.Name);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[KR] Distrib update failed; keeping the local build");
                    setStatus("업데이트 확인 실패 - 로컬 빌드 사용");
                }
            });
        }

        private Version GetUpdaterVersion()
        {
            return Assembly.GetExecutingAssembly().GetName().Version;
        }

        private string getVersion()
        {
            // Accept both "15.0.4.2" and staging names like "15.0.4.2-11-g451b17c29".
            var versionRgx = new Regex(@"^(\d+\.\d+\.\d+\.\d+)");
            var hooks = new DirectoryInfo(Path.Combine(addonDirectory.FullName, "Hooks"));
            var version = new Version("0.0.0.0");

            if (hooks.Exists)
            {
                foreach (var dir in hooks.GetDirectories("*", SearchOption.TopDirectoryOnly))
                {
                    var match = versionRgx.Match(dir.Name);
                    if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var parsed))
                        continue;
                    if (parsed > version)
                        version = parsed;
                }
            }

            if (version != new Version("0.0.0.0"))
                return version.ToString();

            // Local portable build: only "dev" exists, so read the Dalamud assembly version.
            var devDll = Path.Combine(hooks.FullName, "dev", "Dalamud.dll");
            if (File.Exists(devDll))
            {
                try
                {
                    return AssemblyName.GetAssemblyName(devDll).Version?.ToString() ?? version.ToString();
                }
                catch
                {
                    // ignore and fall through
                }
            }

            return version.ToString();
        }


        public FormMain()
        {
            InitLogging();
            InitializeComponent();
            InitializeDeleteShit();
            dalamudLoadingOverlay = new DalamudLoadingOverlay(this);
            dalamudLoadingOverlay.OnProgressBar += setProgressBar;
            dalamudLoadingOverlay.OnSetVisible += setVisible;
            dalamudLoadingOverlay.OnStatusLabel += setStatus;

            if (!Directory.Exists(RoamingPath)) Directory.CreateDirectory(RoamingPath);
            DeleteLink();
            CheckPath();

            addonDirectory = new DirectoryInfo(Path.Combine(RoamingPath, "addon"));
            runtimeDirectory = new DirectoryInfo(Path.Combine(RoamingPath, "runtime"));
            assetDirectory = new DirectoryInfo(Path.Combine(RoamingPath, "dalamudAssets"));
            configDirectory = new DirectoryInfo(Path.Combine(RoamingPath));
            //labelVersion.Text = string.Format("Dalamud 버전 : {0}", getVersion());
            string[] strArgs = Environment.GetCommandLineArgs();
            if (strArgs.Length >= 2 && strArgs[1].Equals("-startup"))
            {
                //this.WindowState = FormWindowState.Minimized;
                //this.ShowInTaskbar = false;
                if (firstHideHint)
                {
                    firstHideHint = false;
                    this.DalamudUpdaterIcon.ShowBalloonTip(2000, "자동 시작 완료", "백그라운드에서 실행 중입니다.", ToolTipIcon.Info);
                }
            }
            dalamudUpdater = new DalamudUpdater(addonDirectory, runtimeDirectory, assetDirectory, configDirectory);
            dalamudUpdater.Overlay = dalamudLoadingOverlay;
            dalamudUpdater.OnUpdateEvent += DalamudUpdater_OnUpdateEvent;
            InitializeConfig();
            labelVer.Text = $"v{Assembly.GetExecutingAssembly().GetName().Version}";
            UpdateFormConfig();
            UpdateSelf();

            SetDalamudVersion();

            CheckUpdate();
            InitializePIDCheck();
        }

        private void DalamudUpdater_OnUpdateEvent(DalamudUpdater.DownloadState value)
        {
            this.isCheckingUpdate = false;
            switch (value)
            {
                case DalamudUpdater.DownloadState.Failed:
                    MessageBox.Show("Dalamud 업데이트 실패", windowsTitle, MessageBoxButtons.YesNo);
                    setStatus("Dalamud 업데이트 실패");
                    break;
                case DalamudUpdater.DownloadState.Unknown:
                    setStatus("알 수 없는 오류");
                    break;
                case DalamudUpdater.DownloadState.NoIntegrity:
                    setStatus("Dalamud가 게임과 호환되지 않습니다");
                    break;
                case DalamudUpdater.DownloadState.Done:
                    SetDalamudVersion();
                    setStatus("업데이트 완료");
                    break;
                case DalamudUpdater.DownloadState.Checking:
                    setStatus("업데이트 확인 중...");
                    isCheckingUpdate = true;
                    break;
            }
        }

        public void SetDalamudVersion()
        {
            var verStr = string.Format("Dalamud 버전 : {0}", getVersion());
            if (this.labelVersion.InvokeRequired)
            {
                Action<string> actionDelegate = (x) => { labelVersion.Text = x; };
                this.labelVersion.Invoke(actionDelegate, verStr);
            }
            else
            {
                labelVersion.Text = verStr;
            }
        }
        #region init
        private static void InitLogging()
        {
            var baseDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            var logPath = Path.Combine(baseDirectory, "Dalamud.Updater.log");

            var levelSwitch = new LoggingLevelSwitch();

#if DEBUG
            levelSwitch.MinimumLevel = LogEventLevel.Verbose;
#else
            levelSwitch.MinimumLevel = LogEventLevel.Information;
#endif


            Log.Logger = new LoggerConfiguration()
                //.WriteTo.Console(standardErrorFromLevel: LogEventLevel.Verbose)
                .WriteTo.Async(a => a.File(logPath))
                .MinimumLevel.ControlledBy(levelSwitch)
                .CreateLogger();
        }
        private void InitializeConfig()
        {
            this.config = Config.Load(Path.Combine(Directory.GetParent(Assembly.GetExecutingAssembly().Location).FullName, "DalamudUpdaterConfig.json"));
        }

        private void InitializeDeleteShit()
        {
            // KR portable build: never delete files from the current working directory.
        }

        private void InitializePIDCheck()
        {
            var thread = new Thread(() =>
            {
                while (this.isThreadRunning)
                {
                    try
                    {
                        if (this.isCheckingUpdate) throw new Exception("Dalamud 업데이트 중...");
                        //var newPidList = Process.GetProcessesByName("ffxiv_dx11").Where(process =>
                        //{
                        //    return !process.MainWindowTitle.Contains("FINAL FANTASY XIV");
                        //}).ToList().ConvertAll(process => process.Id.ToString()).ToArray();
                        // FF를 켰는데 왜 감지되지 않을까.jpg
                        // KR/global: the game window title contains "FINAL FANTASY XIV", so the old
                        // title-based filter hid the game. Just take every ffxiv_dx11 process.
                        var newPidList = Process.GetProcessesByName("ffxiv_dx11")
                                                .Select(process => process.Id.ToString())
                                                .ToArray();
                        var newHash = String.Join(", ", newPidList).GetHashCode();
                        var oldPidList = this.comboBoxFFXIV.Items.Cast<Object>().Select(item => item.ToString()).ToArray();
                        var oldHash = String.Join(", ", oldPidList).GetHashCode();
                        if (oldHash != newHash && this.comboBoxFFXIV.IsHandleCreated)
                        {
                            this.comboBoxFFXIV.Invoke((MethodInvoker)delegate
                            {
                                // Running on the UI thread
                                comboBoxFFXIV.Items.Clear();
                                comboBoxFFXIV.Items.AddRange(newPidList);
                                if (newPidList.Length > 0)
                                {
                                    if (!comboBoxFFXIV.DroppedDown)
                                        this.comboBoxFFXIV.SelectedIndex = 0;
                                    if (this.checkBoxAutoInject.Checked)
                                    {
                                        foreach (var pidStr in newPidList)
                                        {
                                            //Thread.Sleep((int)(this.injectDelaySeconds * 1000));
                                            var pid = int.Parse(pidStr);
                                            if (Process.GetProcessById(pid).ProcessName != "ffxiv_dx11")
                                            {
                                                this.DalamudUpdaterIcon.ShowBalloonTip(2000, "게임을 찾을 수 없음", $"프로세스 {pid}는 DX11 클라이언트가 아닙니다.", ToolTipIcon.Warning);
                                                Log.Information("{pid} is not dx11", pid);
                                                continue;
                                            }
                                            if (this.Inject(pid, (int)(this.config.InjectDelaySeconds * 1000)))
                                            {
                                                this.DalamudUpdaterIcon.ShowBalloonTip(2000, "주입 완료", $"프로세스 {pid}에 주입했습니다.", ToolTipIcon.Info);
                                            }
                                        }
                                    }
                                }
                            });
                        }
                    }
                    catch
                    {

                    }
                    Thread.Sleep(1000);
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        #endregion
        private void FormMain_Load(object sender, EventArgs e)
        {
        }

        private void UpdateFormConfig()
        {
            this.checkBoxAutoInject.Checked = this.config.AutoInject.Value;
            this.checkBoxAutoStart.Checked = this.config.AutoStart.Value;
            this.delayBox.Value = (decimal)this.config.InjectDelaySeconds;
            this.checkBoxSafeMode.Checked = this.config.SafeMode.Value;
        }

        private void UpdateSelf()
        {
            // KR portable build: no launcher self-update (it would pull the CN launcher).
        }


        private void FormMain_Disposed(object sender, EventArgs e)
        {
            this.isThreadRunning = false;
        }

        private void FormMain_FormClosing(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            this.WindowState = FormWindowState.Minimized;
            this.Hide();
            //this.FormBorderStyle = FormBorderStyle.SizableToolWindow;
            //this.ShowInTaskbar = false;
            //this.Visible = false;
            if (firstHideHint)
            {
                firstHideHint = false;
                this.DalamudUpdaterIcon.ShowBalloonTip(2000, "트레이로 이동", "트레이 아이콘을 클릭하면 창이 다시 나타납니다.", ToolTipIcon.Info);
            }
        }

        private void DalamudUpdaterIcon_MouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                //if (this.WindowState == FormWindowState.Minimized)
                //{
                //    this.WindowState = FormWindowState.Normal;
                //    this.FormBorderStyle = FormBorderStyle.FixedDialog;
                //    this.ShowInTaskbar = true;
                //}
                if (this.WindowState == FormWindowState.Minimized)
                {
                    this.Show();
                    this.WindowState = FormWindowState.Normal;
                }
                this.Activate();
            }
        }

        private void ShowToolStripMenuItem_Click(object sender, EventArgs e)
        {
            //WindowState = FormWindowState.Normal;
            if (!this.Visible) this.Visible = true;
            this.Activate();
        }
        private void ExitToolStripMenuItem_Click(object sender, EventArgs e)
        {
            this.Dispose();
            //this.Close();
            this.DalamudUpdaterIcon.Dispose();
            Application.Exit();
        }

        private void ButtonCheckForUpdate_Click(object sender, EventArgs e)
        {
            if (this.comboBoxFFXIV.SelectedItem != null)
            {
                var pid = int.Parse((string)this.comboBoxFFXIV.SelectedItem);
                var process = Process.GetProcessById(pid);
                if (isInjected(process))
                {
                    var choice = MessageBox.Show("ffxiv_dx11.exe가 실행 중입니다. Dalamud를 업데이트하려면 게임을 종료해야 합니다. 종료할까요?", "게임 종료",
                                    MessageBoxButtons.YesNo,
                                    MessageBoxIcon.Information);
                    if (choice == DialogResult.Yes)
                    {
                        process.Kill();
                    }
                    else
                    {
                        return;
                    }
                }
            }
            CheckUpdate();
        }

        private void comboBoxFFXIV_Clicked(object sender, EventArgs e)
        {

        }

        private void linkLabel1_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            Process.Start("https://github.com/pulip/DalamudUpdaterKR");
        }

        // KR portable: keep all data next to the launcher instead of %APPDATA%.
        public readonly string RoamingPath = Path.Combine(
            Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? Environment.CurrentDirectory,
            "data");

        private void DeleteLink()
        {
            // KR portable build: this used to wipe every reparse point under RoamingPath (a CN-only
            // migration cleanup). A portable install may intentionally keep links (e.g. the .NET
            // runtime junction next to Dalamud.Boot.dll), so leave them alone.
        }

        public void CheckPath()
        {
            if (!Directory.Exists(Path.Combine(RoamingPath, "addon")))
            {
                Log.Warning($"Moving Roaming to AppData");
                var oldRoamingPath = Path.Combine(Directory.GetParent(Assembly.GetExecutingAssembly().Location)!.FullName, "XIVLauncher");
                if (!Directory.Exists(oldRoamingPath)) return;

                Directory.CreateDirectory(RoamingPath);
                Copy(oldRoamingPath, RoamingPath);
                //Directory.Delete(oldRoamingPath, true);
            }
        }

        private static readonly List<string> Needed = ["addon", "backups", "dalamudAssets", /*"devPlugins",*/ "installedPlugins", "pluginConfigs", "runtime"];

        private static void Copy(string sourcePath, string destPath)
        {
            foreach (var file in Directory.GetFiles(sourcePath))
            {
                var dest = Path.Combine(destPath, Path.GetFileName(file));
                File.Copy(file, dest, true);
            }

            foreach (var directory in Directory.GetDirectories(sourcePath))
            {
                if (sourcePath == Path.Combine(Directory.GetParent(Assembly.GetExecutingAssembly().Location)!.FullName, "XIVLauncher"))
                {
                    if (!Needed.Contains(Path.GetFileName(directory)))
                        continue;
                }

                var destDir = Path.Combine(destPath, Path.GetFileName(directory));
                if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);
                Copy(directory, destDir);
            }
        }


        private DalamudStartInfo GeneratingDalamudStartInfo(Process process, string dalamudPath, int injectDelay)
        {
            var ffxivDir = Path.GetDirectoryName(process.MainModule.FileName);
            //appDataDir

            var gameVerStr = File.ReadAllText(Path.Combine(ffxivDir, "ffxivgame.ver"));

            var startInfo = new DalamudStartInfo
            {
                ConfigurationPath = Path.Combine(RoamingPath, "dalamudConfig.json"),
                PluginDirectory = Path.Combine(RoamingPath, "installedPlugins"),
                DefaultPluginDirectory = Path.Combine(RoamingPath, "devPlugins"),
                RuntimeDirectory = runtimeDirectory.FullName,
                AssetDirectory = Path.Combine(RoamingPath, "dalamudAssets"),
                GameVersion = gameVerStr,
                Language = "Korean", // KR client (Dalamud ClientLanguage.Korean)
                OptOutMbCollection = false,
                WorkingDirectory = dalamudPath,
                DelayInitializeMs = injectDelay
            };

            return startInfo;
        }

        private bool isInjected(Process process)
        {
            try
            {
                for (var j = 0; j < process.Modules.Count; j++)
                {
                    if (process.Modules[j].ModuleName == "Dalamud.dll")
                    {
                        return true;
                    }
                }
            }
            catch
            {

            }
            return false;
        }

        private void DetectSomeShit(Process process)
        {
            try
            {
                for (var j = 0; j < process.Modules.Count; j++)
                {
                    if (process.Modules[j].ModuleName == "ws2detour_x64.dll")
                    {
                        MessageBox.Show("네트워크 가속기 프로세스 모드가 감지되었습니다. 주입이 되지 않을 수 있습니다.\n라우터 모드를 사용하세요.", windowsTitle, MessageBoxButtons.OK);
                    }
                }
            }
            catch
            {
            }
        }

        private bool IsZombieProcess(int pid)
        {
            try
            {
                var process = Process.GetProcessById(pid);
                var mainModule = process.MainModule;
                var handle = SystemHelper.OpenProcess(0x001F0FFF, true, process.Id);
                if (handle == IntPtr.Zero)
                    throw new Exception("ERROR: OpenProcess()");
                SystemHelper.CloseHandle(handle);
            }
            catch (Exception ex)
            {
                MessageBox.Show("""
                    프로세스에 접근할 수 없습니다.
                    1. 보안 프로그램에서 Dalamud와 관련 폴더를 예외 처리하세요.
                    2. 작업 관리자에서 종료되지 않은 FFXIV 프로세스가 있는지 확인하고 종료하세요.
                    3. PC를 다시 시작해 보세요.

                    """ + ex.Message, windowsTitle, MessageBoxButtons.YesNo);
                return true;
            }
            return false;
        }

        private bool Inject(int pid, int injectDelay = 0)
        {
            injectTimes = 0;
            var process = Process.GetProcessById(pid);
            if (process.ProcessName != "ffxiv_dx11")
            {
                Log.Error("{pid} is not dx11", pid);
                MessageBox.Show("이 프로세스는 DX11 버전 FFXIV가 아니므로 Dalamud를 사용할 수 없습니다.", windowsTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (IsZombieProcess(pid)) {
                return false;
            }
            if (isInjected(process))
            {
                return false;
            }
            DetectSomeShit(process);
            //var dalamudStartInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes(GeneratingDalamudStartInfo(process)));
            //var startInfo = new ProcessStartInfo(injectorFile, $"{pid} {dalamudStartInfo}");
            //startInfo.WorkingDirectory = dalamudPath.FullName;
            //Process.Start(startInfo);
            Log.Information($"[Updater] dalamudUpdater.State:{dalamudUpdater.State}");
            if (dalamudUpdater.State == DalamudUpdater.DownloadState.NoIntegrity)
            {
                if (MessageBox.Show("현재 Dalamud 버전이 게임과 호환되지 않을 수 있습니다. 주입할까요?", windowsTitle, MessageBoxButtons.YesNo) != DialogResult.Yes)
                {
                    return false;
                }
            }
            //return false;
            var dalamudStartInfo = GeneratingDalamudStartInfo(process, Directory.GetParent(dalamudUpdater.Runner.FullName).FullName, injectDelay);
            var environment = new Dictionary<string, string>();
            // No use cuz we're injecting instead of launching, the Dalamud.Boot.dll is reading environment variables from ffxiv_dx11.exe
            /*
            var prevDalamudRuntime = Environment.GetEnvironmentVariable("DALAMUD_RUNTIME");
            if (string.IsNullOrWhiteSpace(prevDalamudRuntime))
                environment.Add("DALAMUD_RUNTIME", runtimeDirectory.FullName);
            */
            WindowsDalamudRunner.Inject(dalamudUpdater.Runner, process.Id, environment, DalamudLoadMethod.DllInject, dalamudStartInfo, this.safeMode);
            return true;
        }

        private void ButtonInject_Click(object sender, EventArgs e)
        {
            if (this.isCheckingUpdate) {
                injectTimes++;
                if (injectTimes == 3)
                {
                    MessageBox.Show("업데이트가 끝날 때까지 기다려 주세요.", "업데이트 중", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                else if (checkTimes == 4)
                {
                    MessageBox.Show("조금만 기다려 주세요.", "업데이트 중", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                else if (checkTimes > 5)
                {
                    MessageBox.Show("연타하지 마세요!", "업데이트 중", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                else
                {
                    MessageBox.Show("업데이트가 끝난 뒤에 주입하세요.", "업데이트 중", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }

            if (this.comboBoxFFXIV.SelectedItem != null
                && this.comboBoxFFXIV.SelectedItem.ToString().Length > 0)
            {
                var pidStr = this.comboBoxFFXIV.SelectedItem.ToString();
                if (int.TryParse(pidStr, out var pid))
                {
                    if (Inject(pid))
                    {
                        Log.Information("[DINJECT] Inject finished.");
                    }
                }
                else
                {
                    MessageBox.Show("게임 프로세스 ID를 해석하지 못했습니다.", "게임을 찾을 수 없음",
                                    MessageBoxButtons.OK,
                                    MessageBoxIcon.Error);
                }
            }
            else
            {
                MessageBox.Show("게임 프로세스를 선택하지 않았습니다.", "게임을 찾을 수 없음",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
            }

        }
        private void SetAutoRun(bool value)
        {
            string strFilePath = Application.ExecutablePath;
            try
            {
                SystemHelper.SetAutoRun($"\"{strFilePath}\"" + " -startup", "DalamudAutoInjector", value);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void checkBoxAutoStart_CheckedChanged(object sender, EventArgs e)
        {
            this.config.AutoStart = checkBoxAutoStart.Checked;
            SetAutoRun(this.config.AutoStart.Value);
            this.config.Save();
        }

        private void checkBoxAutoInject_CheckedChanged(object sender, EventArgs e)
        {
            this.config.AutoInject = checkBoxAutoInject.Checked;
            this.config.Save();
        }

        private void delayBox_ValueChanged(object sender, EventArgs e)
        {
            this.config.InjectDelaySeconds = (double)delayBox.Value;
            this.config.Save();
        }

        private void setProgressBar(int v)
        {
            if (this.toolStripProgressBar1.Owner.InvokeRequired)
            {
                Action<int> actionDelegate = (x) => { toolStripProgressBar1.Value = x; };
                this.toolStripProgressBar1.Owner.Invoke(actionDelegate, v);
            }
            else
            {
                this.toolStripProgressBar1.Value = v;
            }
        }
        private void setStatus(string v)
        {
            if (toolStripStatusLabel1.Owner.InvokeRequired)
            {
                Action<string> actionDelegate = (x) => { toolStripStatusLabel1.Text = x; };
                this.toolStripStatusLabel1.Owner.Invoke(actionDelegate, v);
            }
            else
            {
                this.toolStripStatusLabel1.Text = v;
            }
        }
        private void setVisible(bool v)
        {
            if (toolStripProgressBar1.Owner.InvokeRequired)
            {
                Action<bool> actionDelegate = (x) =>
                {
                    toolStripProgressBar1.Visible = x;
                    //toolStripStatusLabel1.Visible = v; 
                };
                this.toolStripStatusLabel1.Owner.Invoke(actionDelegate, v);
            }
            else
            {
                toolStripProgressBar1.Visible = v;
                //toolStripStatusLabel1.Visible = v;
            }
        }

        private bool safeMode = false;
        private void checkBox1_CheckedChanged(object sender, EventArgs e)
        {
            this.safeMode = this.checkBoxSafeMode.Checked;
        }

        #region DeleteLink

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetFileAttributesEx(string lpFileName, int fInfoLevelId, out WIN32_FILE_ATTRIBUTE_DATA fileData);

        [StructLayout(LayoutKind.Sequential)]
        private struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public FileAttributes dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
        }

        public static bool IsSymbolicLink(string path)
        {
            if (GetFileAttributesEx(path, 0, out WIN32_FILE_ATTRIBUTE_DATA fileAttributesData))
            {
                return (fileAttributesData.dwFileAttributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }

            return false;
        }

        public static void DeleteSymbolicLink(string path)
        {
            if (IsSymbolicLink(path))
            {
                // 경로가 파일인지 디렉터리인지 확인한 뒤 삭제합니다.
                if (Directory.Exists(path))
                {
                    // 디렉터리 심볼릭 링크인 경우
                    Directory.Delete(path);
                    //Console.WriteLine($"Symbolic link directory '{path}' was deleted.");
                }
                else if (File.Exists(path))
                {
                    // 파일 심볼릭 링크인 경우
                    File.Delete(path);
                    //Console.WriteLine($"Symbolic link file '{path}' was deleted.");
                }
            }
        }

        #endregion

    }
}
