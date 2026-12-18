// ADOFAI 모드·맵 딸깍 설치기
// - GitHub 릴리스(mj0284/adofai-setting)의 mods.zip(모드 + Doorstop + Unity Mod Manager)을 얼불춤 폴더에,
//   maps-N.zip 을 문서\[ADOFAI CUSTOM] 에 설치합니다.
// - exe 끝에 payload.zip 이 덧붙어 있으면(오프라인 빌드) 모드는 그것을 씁니다.
// - 모드의 Info.json(LoadAfter / Requirements)을 읽어서 필요한 모드(JALib 등)를 자동으로 같이 설치합니다.
// - JipperResourcePack 설치기처럼 Steam 레지스트리 + libraryfolders.vdf 로 얼불춤 폴더를 찾습니다.
// .NET Framework 4.x 의 기본 csc(C# 5)로 빌드되도록 최신 문법은 쓰지 않습니다.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ADOFAI Mod Installer")]
[assembly: AssemblyProduct("ADOFAI Mod Installer")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace AdofaiModInstaller
{
    class ModEntry
    {
        public string Id;
        public string DisplayName;
        public string Version;
        public string Folder;              // payload 안의 폴더 이름 (Mods/<Folder>/)
        public List<string> Deps = new List<string>();
        public bool Required;              // Doorstop / UMM 처럼 항상 설치되는 항목
        public string Kind;                // "doorstop", "umm", "mod"

        public override string ToString()
        {
            if (Kind == "doorstop") return "[필수] Doorstop (winhttp.dll) - 모드 로더";
            if (Kind == "umm") return "[필수] Unity Mod Manager";
            string s = DisplayName + "  v" + Version;
            if (Deps.Count > 0) s += "   ← 필요: " + string.Join(", ", Deps.ToArray());
            return s;
        }
    }

    static class Program
    {
        public static string StartPath;     // 관리자 권한으로 재실행할 때 넘겨받는 얼불춤 폴더

        [STAThread]
        static void Main(string[] args)
        {
            // 260자 넘는 경로 허용 (.NET 4.6.2+). 맵 경로가 길어도 \\?\ 접두사로 풀 수 있게 합니다.
            try
            {
                AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
                AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            }
            catch { }
            // 동시 다운로드: .NET 기본값은 한 사이트에 연결 2개뿐이라 늘려 줌
            ServicePointManager.DefaultConnectionLimit = 64;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            // 숨은 옵션: --silent <얼불춤 폴더> <로그 파일> [--docs <문서 폴더>] [--source <릴리스 파일 폴더>] [--no-maps] [--no-drive]
            //  → 창 없이 전체 설치 (테스트/고급 사용자용)
            if (args.Length >= 3 && args[0] == "--silent")
            {
                for (int i = 3; i < args.Length; i++)
                {
                    if (args[i] == "--docs" && i + 1 < args.Length) DocsOverride = args[++i];
                    else if (args[i] == "--source" && i + 1 < args.Length) LocalSource = args[++i];
                    else if (args[i] == "--no-maps") NoMaps = true;
                    else if (args[i] == "--no-drive") NoDrive = true;
                }
                string log;
                try { log = InstallerForm.SilentInstall(args[1]); }
                catch (Exception ex) { log = "ERROR: " + ex; }
                File.WriteAllText(args[2], log, Encoding.UTF8);
                return;
            }
            if (args.Length > 0) StartPath = args[0];
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool created;
            using (var mutex = new Mutex(true, "Local\\AdofaiModInstaller", out created))
            {
                if (!created)
                {
                    MessageBox.Show("설치기가 이미 실행 중입니다.", "ADOFAI 모드 설치기");
                    return;
                }
                Application.Run(new InstallerForm());
            }

            // 게임 폴더에 쓸 수 없어서 관리자 권한 재실행을 고른 경우 (뮤텍스를 놓은 뒤 실행)
            if (RelaunchAsAdminPath != null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = Application.ExecutablePath,
                        Arguments = "\"" + RelaunchAsAdminPath.TrimEnd('\\') + "\"",
                        Verb = "runas",
                        UseShellExecute = true
                    });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    MessageBox.Show("관리자 권한 실행이 취소되었습니다.", "ADOFAI 모드 설치기");
                }
            }
        }

        public static string RelaunchAsAdminPath;
        public static string DocsOverride;   // 테스트용: 맵을 풀 문서 폴더
        public static string LocalSource;    // 테스트용: GitHub 대신 이 폴더의 릴리스 파일 사용
        public static bool NoMaps;
        public static bool NoDrive;          // 테스트용: 드라이브를 쓰지 않고 GitHub 맵 백업으로 설치
    }

    // 구글 드라이브 공개 폴더 안의 맵 zip 하나
    class DriveFile
    {
        public string Id, Name;
        public long Size;       // 0 이면 받을 수 없는 파일
        public string Path;     // 임시로 받아 두는 위치
        public long Left;       // 아직 못 받은 바이트
        public volatile bool Failed;
    }

    class RemoteFile
    {
        public string Name;
        public long Size;
    }

    // 파일의 일부 구간만 읽는 스트림 (ZipArchive 가 exe 끝의 zip 만 보도록)
    class SubStream : Stream
    {
        readonly Stream inner;
        readonly long start, length;
        long pos;

        public SubStream(Stream inner, long start, long length)
        {
            this.inner = inner; this.start = start; this.length = length;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return length; } }
        public override long Position
        {
            get { return pos; }
            set
            {
                if (value < 0) throw new IOException("Seek before start");
                pos = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long left = length - pos;
            if (left <= 0) return 0;
            if (count > left) count = (int)left;
            inner.Position = start + pos;
            int n = inner.Read(buffer, offset, count);
            pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long p = origin == SeekOrigin.Begin ? offset : origin == SeekOrigin.Current ? pos + offset : length + offset;
            Position = p;
            return pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    class InstallerForm : Form
    {
        const string GameExe = "A Dance of Fire and Ice.exe";
        const string GameData = "A Dance of Fire and Ice_Data";
        const string JipperApi = "https://api.github.com/repos/Jongye0l/JipperResourcePack/releases/latest";
        const string JipperDl = "https://github.com/Jongye0l/JipperResourcePack/releases/download/";
        // 모드·맵 데이터가 올라가 있는 GitHub 릴리스 (API 대신 latest/download 링크라 요청 수 제한이 없음)
        const string ReleaseRepo = "mj0284/adofai-setting";
        const string ReleaseBase = "https://github.com/" + ReleaseRepo + "/releases/latest/download/";
        const string MapsFolderName = "[ADOFAI CUSTOM]";

        TextBox pathBox;
        Label pathStatus;
        CheckedListBox modList;
        CheckBox keepSettings, jipperOnline, mapsCheck;
        Label stepLabel;
        Button installBtn, browseBtn, playBtn, allBtn, noneBtn;
        ProgressBar progress;
        TextBox logBox;

        List<ModEntry> entries = new List<ModEntry>();
        bool suppressCheck;
        bool ready;                          // 설치 데이터 준비 완료
        string modsZipPath;                  // 내려받은 mods.zip (exe 에 데이터가 붙어 있으면 null)
        List<RemoteFile> remoteFiles;        // 릴리스의 files.txt 목록 (못 받으면 null)
        string driveFolder;                  // files.txt 에 적힌 맵용 구글 드라이브 폴더 ID (없으면 null)
        List<DriveFile> driveFiles;          // 드라이브 폴더의 맵 zip 목록 (못 읽으면 null → GitHub 맵 백업 사용)
        string mapsNote;                     // 완료 창에 덧붙일 안내

        public InstallerForm()
        {
            Text = "ADOFAI 모드·맵 딸깍 설치기";
            Font = new Font("Malgun Gothic", 9f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(640, 690);
            MinimumSize = new Size(560, 600);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label
            {
                Text = "불과 얼음의 춤에 모드와 맵을 설치합니다",
                Font = new Font("Malgun Gothic", 14f, FontStyle.Bold),
                Location = new Point(16, 12), AutoSize = true
            };
            var sub = new Label
            {
                Text = "모드(+ Doorstop · Unity Mod Manager · 필요한 모드)는 게임에, 맵은 문서\\[ADOFAI CUSTOM] 에 설치합니다.",
                Location = new Point(18, 44), AutoSize = true, ForeColor = Color.DimGray
            };

            var pathLabel = new Label { Text = "얼불춤 폴더", Location = new Point(16, 76), AutoSize = true };
            pathBox = new TextBox { Location = new Point(16, 96), Width = 520, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            browseBtn = new Button { Text = "찾아보기", Location = new Point(544, 94), Width = 80, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            pathStatus = new Label { Location = new Point(16, 122), AutoSize = true };

            var listLabel = new Label { Text = "설치할 항목 (필요한 모드는 자동으로 체크됩니다)", Location = new Point(16, 148), AutoSize = true };
            allBtn = new Button { Text = "전체 선택", Location = new Point(456, 142), Width = 80, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            noneBtn = new Button { Text = "선택 해제", Location = new Point(544, 142), Width = 80, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            modList = new CheckedListBox
            {
                Location = new Point(16, 172), Size = new Size(608, 230), CheckOnClick = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, IntegralHeight = false
            };

            keepSettings = new CheckBox
            {
                Text = "이미 설치된 모드의 설정 파일은 덮어쓰지 않기 (권장)", Checked = true,
                Location = new Point(16, 408), AutoSize = true
            };
            mapsCheck = new CheckBox
            {
                Text = "맵도 설치 → 문서\\[ADOFAI CUSTOM]", Checked = true, Enabled = false,
                Location = new Point(16, 430), AutoSize = true
            };
            jipperOnline = new CheckBox
            {
                Text = "지퍼 리소스팩은 GitHub 최신 버전으로 받기 (실패하면 내장 버전 사용)", Checked = true,
                Location = new Point(16, 452), AutoSize = true, Visible = false
            };

            stepLabel = new Label { Location = new Point(16, 478), Size = new Size(608, 18), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, ForeColor = Color.DimGray };
            progress = new ProgressBar { Location = new Point(16, 498), Size = new Size(608, 18), Maximum = 1000, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            logBox = new TextBox
            {
                Location = new Point(16, 522), Size = new Size(608, 118), Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            playBtn = new Button { Text = "얼불춤 실행", Location = new Point(416, 650), Size = new Size(100, 30), Enabled = false, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            installBtn = new Button { Text = "설치", Location = new Point(524, 650), Size = new Size(100, 30), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };

            Controls.AddRange(new Control[] { title, sub, pathLabel, pathBox, browseBtn, pathStatus, listLabel, allBtn, noneBtn,
                modList, keepSettings, mapsCheck, jipperOnline, stepLabel, progress, logBox, playBtn, installBtn });

            browseBtn.Click += delegate { Browse(); };
            pathBox.TextChanged += delegate { ValidatePath(); };
            modList.ItemCheck += OnItemCheck;
            allBtn.Click += delegate { SetAll(true); };
            noneBtn.Click += delegate { SetAll(false); };
            installBtn.Click += delegate { StartInstall(); };
            playBtn.Click += delegate { LaunchGame(); };

            Load += delegate { Init(); };
        }

        // ───────────────────────── 초기화 ─────────────────────────

        void Init()
        {
            string found = IsGameDir(Program.StartPath) ? Program.StartPath : FindAdofai();
            pathBox.Text = found ?? "";
            if (found == null) Log("얼불춤 폴더를 자동으로 찾지 못했습니다. '찾아보기'로 선택해주세요.");

            bool hasPayload = HasPayload();
            SetBusy(true);
            Log(hasPayload ? "exe 에 들어 있는 모드 데이터를 사용합니다." : "GitHub 릴리스에서 설치 데이터를 받는 중...");
            Task.Factory.StartNew(delegate
            {
                string error = null;
                try { PrepareData(!hasPayload); }
                catch (Exception ex) { error = ex.Message; }
                Invoke(new Action(delegate
                {
                    SetBusy(false);
                    if (error != null && !hasPayload && modsZipPath == null)
                    {
                        Log("✖ 설치 데이터를 받지 못했습니다: " + error);
                        MessageBox.Show("GitHub 에서 설치 데이터를 받지 못했습니다.\n인터넷 연결을 확인하고 다시 실행해주세요.\n\n" + error,
                            Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        installBtn.Enabled = false;
                        return;
                    }
                    try { ReadEntries(); }
                    catch (Exception ex)
                    {
                        MessageBox.Show("설치 데이터를 읽지 못했습니다.\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    suppressCheck = true;
                    foreach (var e in entries) modList.Items.Add(e, true);
                    suppressCheck = false;
                    jipperOnline.Visible = entries.Any(x => x.Id.Equals("JipperResourcePack", StringComparison.OrdinalIgnoreCase));

                    var maps = MapParts();
                    bool drive = driveFiles != null;
                    bool hasMaps = drive || maps.Count > 0;
                    mapsCheck.Enabled = mapsCheck.Checked = hasMaps;
                    mapsCheck.Text = hasMaps
                        ? "맵도 설치 → " + Path.Combine(DocsDir(), MapsFolderName) + "  (" + FormatMB(drive ? driveFiles.Sum(m => m.Size) : maps.Sum(m => m.Size)) + ")"
                        : "맵 설치 (릴리스에서 맵 파일을 찾지 못함)";

                    ready = true;
                    SetStep("준비 완료", 0, 0);
                    ValidatePath();
                    Log("설치 가능한 모드 " + entries.Count(x => x.Kind == "mod") + "개" + (drive ? ", 드라이브 맵 " + driveFiles.Count + "개" : maps.Count > 0 ? ", 맵 압축 파일 " + maps.Count + "개" : "") + "를 불러왔습니다.");
                }));
            });
        }

        // files.txt 목록을 받고, 필요하면 mods.zip 을 내려받습니다
        void PrepareData(bool needMods)
        {
            try { remoteFiles = FetchFileList(); }
            catch (Exception ex)
            {
                remoteFiles = null;
                if (needMods) throw;
                Log("  (릴리스 목록을 받지 못해 맵 설치는 건너뜁니다: " + ex.Message + ")");
                return;
            }
            // 드라이브 맵 목록은 mods.zip 을 받는 동안 같이 읽습니다
            var drive = driveFolder != null && !Program.NoDrive && !Program.NoMaps ? Task.Factory.StartNew(delegate { LoadDriveList(); }, TaskCreationOptions.LongRunning) : null;
            try { if (needMods) FetchMods(); }
            finally { if (drive != null) drive.Wait(); }
        }

        void FetchMods()
        {
            var mods = remoteFiles.FirstOrDefault(f => f.Name.Equals("mods.zip", StringComparison.OrdinalIgnoreCase));
            if (mods == null) throw new Exception("릴리스에 mods.zip 이 없습니다");
            modsZipPath = GetAsset(mods, delegate (long d, double mbps)
            {
                SetStep("모드 데이터(mods.zip) 받는 중  " + FormatMB(d) + " / " + FormatMB(mods.Size) + "  (" + mbps.ToString("0.0") + " MB/s)", d, mods.Size);
            });
        }

        static string DocsDir()
        {
            return Program.DocsOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        List<RemoteFile> MapParts()
        {
            if (remoteFiles == null) return new List<RemoteFile>();
            return remoteFiles
                .Where(f => Regex.IsMatch(f.Name, @"^maps(-\d+)?\.zip$", RegexOptions.IgnoreCase))
                .OrderBy(f => { var m = Regex.Match(f.Name, @"\d+"); return m.Success ? int.Parse(m.Value) : 0; })
                .ToList();
        }

        static string FormatMB(long bytes)
        {
            return bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0") + "GB" : (bytes / (double)(1 << 20)).ToString("0") + "MB";
        }

        // ── 릴리스 파일 받기 ──

        List<RemoteFile> FetchFileList()
        {
            string text;
            if (Program.LocalSource != null) text = File.ReadAllText(Path.Combine(Program.LocalSource, "files.txt"), Encoding.UTF8);
            else
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                using (var wc = NewClient()) text = wc.DownloadString(ReleaseBase + "files.txt");
            }
            var list = new List<RemoteFile>();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim().TrimStart('\uFEFF');
                // "# maps-drive<TAB>폴더ID": 맵은 이 드라이브 폴더에서 받음 (예전 설치기는 주석으로 보고 지나가서 maps-N.zip 을 씀)
                var dm = Regex.Match(line, @"^#\s*maps-drive\t([A-Za-z0-9_-]+)$");
                if (dm.Success) driveFolder = dm.Groups[1].Value;
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var parts = line.Split('\t');
                long size;
                if (parts.Length < 2 || !long.TryParse(parts[1], out size)) continue;
                if (parts[0].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                list.Add(new RemoteFile { Name = parts[0], Size = size });
            }
            if (list.Count == 0) throw new Exception("files.txt 가 비어 있습니다");
            return list;
        }

        static string CacheDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "adofai-setting");
            Directory.CreateDirectory(d);
            return d;
        }

        // 릴리스 파일의 로컬 경로를 돌려줍니다 (필요하면 내려받음, 3번까지 재시도)
        // report(받은 바이트, MB/s) 는 다운로드 중 0.25초마다 불립니다.
        string GetAsset(RemoteFile f, Action<long, double> report)
        {
            if (Program.LocalSource != null) return Path.Combine(Program.LocalSource, f.Name);
            string dest = Path.Combine(CacheDir(), f.Name);
            if (File.Exists(dest) && new FileInfo(dest).Length == f.Size) return dest;
            Exception last = null;
            for (int attempt = 1; attempt <= 3 && !abortDownloads; attempt++)
            {
                try
                {
                    Download(ReleaseBase + Uri.EscapeDataString(f.Name), dest, f.Size, report);
                    return dest;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (abortDownloads) break;
                    Log("  " + f.Name + " 다운로드 실패 (" + attempt + "/3): " + ex.Message);
                    Thread.Sleep(2000);
                }
            }
            throw new Exception(f.Name + " 을(를) 받지 못했습니다: " + (last != null ? last.Message : "취소됨"));
        }

        // GitHub 는 연결 하나당 속도가 제한되므로, 파일을 8MB 조각으로 나눠 8개 연결로 동시에 받습니다.
        const int DownloadConnections = 8;
        const long ChunkSize = 8L << 20;
        volatile bool abortDownloads;

        // github.com/.../download/파일 → 실제 CDN 주소 (서명된 주소라 몇 분 뒤 만료됨)
        static string ResolveUrl(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "HEAD";
            req.UserAgent = "AdofaiSetting";
            req.AllowAutoRedirect = true;
            req.Timeout = 30000;
            using (var resp = (HttpWebResponse)req.GetResponse()) return resp.ResponseUri.AbsoluteUri;
        }

        // 파일의 [pos, end] 구간을 받아 같은 위치에 씁니다. 끊기면 받은 곳부터 이어서 다시 시도합니다.
        static void FetchRange(FileStream fs, byte[] buf, long pos, long end, Func<string> url, Action renew, Func<bool> cancelled, Action<int> got)
        {
            for (int attempt = 1; pos <= end; attempt++)
            {
                if (cancelled()) return;
                long before = pos;
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url());
                    req.UserAgent = "AdofaiSetting";
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 30000;
                    req.AddRange(pos, end);
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        if (resp.StatusCode != HttpStatusCode.PartialContent)
                        {
                            req.Abort();
                            throw new Exception("서버가 파일 대신 다른 응답을 보냈습니다 (" + (int)resp.StatusCode + ")");
                        }
                        using (var s = resp.GetResponseStream())
                        {
                            fs.Position = pos;
                            int n;
                            while (pos <= end && (n = s.Read(buf, 0, (int)Math.Min(buf.Length, end - pos + 1))) > 0)
                            {
                                fs.Write(buf, 0, n);
                                pos += n;
                                got(n);
                                if (cancelled()) { req.Abort(); return; }
                            }
                        }
                    }
                    if (pos <= end) throw new IOException("연결이 중간에 끊겼습니다");
                }
                catch (Exception)
                {
                    if (cancelled()) return;
                    if (pos > before) attempt = 1; // 조금이라도 받았으면 계속 이어서
                    if (attempt >= 6) throw;
                    Thread.Sleep(1000 * attempt);
                    try { if (renew != null) renew(); } catch { }
                }
            }
        }

        void Download(string url, string dest, long size, Action<long, double> report)
        {
            if (size <= 0) throw new Exception("파일 크기를 알 수 없습니다");
            string tmp = dest + ".part";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) fs.SetLength(size);
            string cdn = ResolveUrl(url);
            object urlLock = new object();
            long next = 0, done = 0;
            Exception error = null;
            int workers = (int)Math.Max(1, Math.Min(DownloadConnections, (size + ChunkSize - 1) / ChunkSize));
            var threads = new Thread[workers];
            for (int w = 0; w < workers; w++)
            {
                threads[w] = new Thread(delegate ()
                {
                    var buf = new byte[1 << 18];
                    try
                    {
                        using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 16))
                        {
                            while (error == null && !abortDownloads)
                            {
                                long start = Interlocked.Add(ref next, ChunkSize) - ChunkSize;
                                if (start >= size) break;
                                long end = Math.Min(size, start + ChunkSize) - 1;
                                FetchRange(fs, buf, start, end,
                                    delegate { lock (urlLock) return cdn; },
                                    // 만료됐을 수 있으니 CDN 주소를 새로 받아 이어서 받기
                                    delegate { string fresh = ResolveUrl(url); lock (urlLock) cdn = fresh; },
                                    delegate { return error != null || abortDownloads; },
                                    delegate (int n) { Interlocked.Add(ref done, n); });
                            }
                        }
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref error, ex, null); }
                });
                threads[w].IsBackground = true;
                threads[w].Start();
            }
            var sw = Stopwatch.StartNew();
            foreach (var t in threads)
                while (!t.Join(250))
                    report(Interlocked.Read(ref done), Interlocked.Read(ref done) / 1048576.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds));
            if (error != null) throw error;
            if (abortDownloads) throw new Exception("취소됨");
            if (Interlocked.Read(ref done) != size) throw new Exception("크기가 맞지 않습니다 (" + done + " / " + size + ")");
            report(size, size / 1048576.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds));
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(tmp, dest);
        }

        void SetStep(string text, long done, long total)
        {
            if (!IsHandleCreated) return; // --silent 모드
            if (InvokeRequired) { BeginInvoke(new Action<string, long, long>(SetStep), text, done, total); return; }
            stepLabel.Text = text;
            progress.Value = total > 0 ? (int)Math.Min(1000, done * 1000 / total) : 0;
        }

        bool HasPayload()
        {
            try { using (OpenPayload()) { } return true; }
            catch { return false; }
        }

        Stream OpenModsZip()
        {
            if (modsZipPath != null) return new FileStream(modsZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            return OpenPayload();
        }

        // 맵 zip 하나를 root 아래에 풉니다.
        // zipName 이 있으면(드라이브의 맵 zip) 맵마다 폴더 하나가 되게 맞춥니다: zip 안이 폴더 하나로 묶여 있으면 그대로, 아니면 zip 이름으로 폴더를 만듦
        void ExtractMaps(string path, string root, string zipName, ref int files, ref int bad, Action<int, int> progress)
        {
            using (var zip = new ZipArchive(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), ZipArchiveMode.Read))
            {
                var list = zip.Entries.ToList();
                string folder = "";
                if (zipName != null)
                {
                    list = list.Where(e => !Regex.IsMatch(e.FullName, @"(^|[\\/])(__MACOSX[\\/]|\.DS_Store$)")).ToList(); // 맥에서 압축하면 끼는 파일
                    var names = list.Select(e => e.FullName.Replace('\\', '/')).Where(n => !n.EndsWith("/")).ToList();
                    if (names.Count == 0) throw new Exception("zip 이 비어 있습니다");
                    bool wrapped = names.All(n => n.Contains("/")) && names.Select(n => n.Split('/')[0]).Distinct().Count() == 1;
                    if (!wrapped) folder = SafeName(Path.GetFileNameWithoutExtension(zipName)) + "\\";
                }
                for (int k = 0; k < list.Count; k++)
                {
                    var e = list[k];
                    string name = e.FullName.Replace('\\', '/');
                    try
                    {
                        string dst = Path.GetFullPath(Path.Combine(root, folder + name.Replace('/', '\\')));
                        if (!dst.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // zip 경로 탈출 방지
                        if (name.EndsWith("/")) { Directory.CreateDirectory(LongPath(dst)); continue; }
                        Directory.CreateDirectory(LongPath(Path.GetDirectoryName(dst)));
                        string ldst = LongPath(dst);
                        if (File.Exists(ldst)) File.SetAttributes(ldst, FileAttributes.Normal);
                        e.ExtractToFile(ldst, true);
                        files++;
                    }
                    catch (Exception ex)
                    {
                        // 파일 하나가 실패해도 나머지 맵은 계속 설치
                        if (++bad <= 20) Log("  ✖ " + name + " : " + ex.Message);
                    }
                    if (k % 20 == 0 || k == list.Count - 1) progress(k + 1, list.Count);
                }
            }
        }

        static string SafeName(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Trim().TrimEnd('.', ' ');
            return s.Length == 0 ? "map" : s;
        }

        // ── 맵 설치: 구글 드라이브 폴더에서 받고, 안 되면 GitHub 릴리스의 맵 백업(maps-N.zip)으로 ──
        void InstallMaps(string docs)
        {
            mapsNote = null;
            if (driveFiles == null) { InstallMapsFromRelease(docs); return; }
            var failed = InstallMapsFromDrive(docs);
            if (failed.Count == 0) return;
            Log("  드라이브에서 설치하지 못한 맵 " + failed.Count + "개: " + string.Join(", ", failed.ToArray()));
            if (MapParts().Count == 0) throw new Exception("드라이브에서 맵 " + failed.Count + "개를 받지 못했습니다");
            Log("  → GitHub 맵 백업으로 설치합니다.");
            InstallMapsFromRelease(docs);
            mapsNote = "드라이브에서 받지 못한 맵 " + failed.Count + "개는 GitHub 백업으로 설치했습니다.\n(드라이브에 최근 추가한 맵은 백업에 없을 수 있습니다)";
        }

        // ── 구글 드라이브 ──

        static string DriveUrl(string id)
        {
            return "https://drive.usercontent.google.com/download?id=" + id + "&export=download&confirm=t";
        }

        void LoadDriveList()
        {
            try
            {
                var list = new List<DriveFile>();
                ListDriveFolder(driveFolder, 0, list);
                if (list.Count == 0) throw new Exception("폴더에서 맵 zip 을 찾지 못했습니다");
                Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 16 }, delegate (DriveFile f)
                {
                    for (int attempt = 1; attempt <= 3 && f.Size == 0; attempt++)
                    {
                        try { f.Size = ProbeDriveFile(f.Id); }
                        catch { if (attempt < 3) Thread.Sleep(1000 * attempt); }
                    }
                });
                if (list.All(f => f.Size == 0)) throw new Exception("드라이브가 다운로드를 막고 있습니다");
                driveFiles = list;
            }
            catch (Exception ex)
            {
                driveFiles = null;
                Log("드라이브 맵 목록을 읽지 못했습니다 (" + ex.Message + ") → GitHub 맵 백업을 사용합니다.");
            }
        }

        // 공개 폴더의 목록 페이지를 읽습니다 (로그인·API 키 필요 없음). 하위 폴더도 따라갑니다.
        void ListDriveFolder(string folder, int depth, List<DriveFile> list)
        {
            string html = null;
            for (int attempt = 1; html == null; attempt++)
            {
                try { using (var wc = NewClient()) html = wc.DownloadString("https://drive.google.com/embeddedfolderview?id=" + folder + "&hl=en"); }
                catch (Exception) { if (attempt >= 3) throw; Thread.Sleep(1000 * attempt); }
            }
            foreach (Match m in Regex.Matches(html, @"id=""entry-([\w-]+)"".*?href=""([^""]+)"".*?flip-entry-title"">([^<]*)<", RegexOptions.Singleline))
            {
                string id = m.Groups[1].Value, name = WebUtility.HtmlDecode(m.Groups[3].Value);
                if (m.Groups[2].Value.Contains("/folders/")) { if (depth < 3) ListDriveFolder(id, depth + 1, list); }
                else if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) Log("  (드라이브: zip 이 아니라서 건너뜀) " + name);
                else if (list.All(f => f.Id != id)) list.Add(new DriveFile { Id = id, Name = name });
            }
        }

        // 앞 4바이트만 받아서 크기와 zip 인지 확인 (다운로드 한도에 걸리면 zip 대신 안내 페이지가 옴)
        static long ProbeDriveFile(string id)
        {
            var req = (HttpWebRequest)WebRequest.Create(DriveUrl(id));
            req.UserAgent = "AdofaiSetting";
            req.Timeout = req.ReadWriteTimeout = 30000;
            req.AddRange(0, 3);
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                var m = Regex.Match(resp.Headers["Content-Range"] ?? "", @"/(\d+)$");
                if (resp.StatusCode != HttpStatusCode.PartialContent || !m.Success) { req.Abort(); throw new Exception("받을 수 없는 파일"); }
                var b = new byte[4];
                using (var s = resp.GetResponseStream()) ReadFully(s, b);
                if (b[0] != 'P' || b[1] != 'K') throw new Exception("zip 이 아님");
                return long.Parse(m.Groups[1].Value);
            }
        }

        // 작은 파일이 많아서 하나씩 받으면 느립니다. 모든 맵을 조각으로 나눠 한 줄로 세우고 여러 연결이 동시에 받으며,
        // 다 받은 맵부터 바로 압축을 풉니다. 설치하지 못한 맵 이름을 돌려줍니다.
        const int DriveConnections = 12;
        const long DriveChunk = 16L << 20;

        List<string> InstallMapsFromDrive(string docs)
        {
            var all = driveFiles;
            string root = Path.GetFullPath(Path.Combine(docs, MapsFolderName)).TrimEnd('\\') + "\\";
            Directory.CreateDirectory(root);
            long total = Math.Max(1, all.Sum(f => f.Size));
            Log("맵 설치 → " + root.TrimEnd('\\') + " (구글 드라이브 " + all.Count + "개, " + FormatMB(total) + ")");
            var failed = new List<string>();
            var jobs = new Queue<KeyValuePair<DriveFile, long>>();
            string cache = CacheDir();
            foreach (var f in all)
            {
                f.Failed = f.Size == 0;
                if (f.Failed) { failed.Add(f.Name); continue; }
                f.Path = Path.Combine(cache, "drive-" + f.Id + ".part");
                f.Left = f.Size;
                using (var fs = new FileStream(f.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) fs.SetLength(f.Size);
                for (long s = 0; s < f.Size; s += DriveChunk) jobs.Enqueue(new KeyValuePair<DriveFile, long>(f, s));
            }

            long got = 0, unpacked = 0;
            int files = 0, bad = 0, finished = 0, running = DriveConnections;
            var sw = Stopwatch.StartNew();
            double seconds = 0; // 다운로드가 끝난 시각
            using (var ready = new BlockingCollection<DriveFile>())
            using (var timer = new System.Threading.Timer(delegate
            {
                long g = Interlocked.Read(ref got);
                string text = "맵 " + finished + " / " + all.Count + " 설치됨";
                if (seconds == 0) text = "맵 받는 중  " + FormatMB(g) + " / " + FormatMB(total) + "  (" + (g / 1048576.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds)).ToString("0.0") + " MB/s)   ·   " + text;
                SetStep(text, g + Interlocked.Read(ref unpacked), total * 2);
            }, null, 250, 250))
            {
                for (int w = 0; w < DriveConnections; w++)
                {
                    var th = new Thread(delegate ()
                    {
                        var buf = new byte[1 << 18];
                        while (true)
                        {
                            KeyValuePair<DriveFile, long> job;
                            lock (jobs) { if (jobs.Count == 0) break; job = jobs.Dequeue(); }
                            var f = job.Key;
                            if (f.Failed) continue;
                            long end = Math.Min(f.Size, job.Value + DriveChunk) - 1;
                            try
                            {
                                using (var fs = new FileStream(f.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 16))
                                    FetchRange(fs, buf, job.Value, end, delegate { return DriveUrl(f.Id); }, null,
                                        delegate { return f.Failed; }, delegate (int n) { Interlocked.Add(ref got, n); });
                                if (!f.Failed && Interlocked.Add(ref f.Left, -(end - job.Value + 1)) == 0) ready.Add(f);
                            }
                            catch (Exception ex)
                            {
                                bool first;
                                lock (jobs) { first = !f.Failed; f.Failed = true; }
                                if (first) { Log("  ✖ " + f.Name + " 다운로드 실패: " + ex.Message); ready.Add(f); }
                            }
                        }
                        if (Interlocked.Decrement(ref running) == 0) { seconds = sw.Elapsed.TotalSeconds; ready.CompleteAdding(); }
                    });
                    th.IsBackground = true;
                    th.Start();
                }
                foreach (var f in ready.GetConsumingEnumerable())
                {
                    if (f.Failed) { failed.Add(f.Name); continue; }
                    int badBefore = bad;
                    try { ExtractMaps(f.Path, root, f.Name, ref files, ref bad, delegate { }); }
                    catch (Exception ex) { bad++; Log("  ✖ " + f.Name + " : " + ex.Message); }
                    if (bad > badBefore) failed.Add(f.Name);
                    else Log("  [맵 " + (++finished) + "/" + all.Count + "] " + f.Name + " 완료");
                    Interlocked.Add(ref unpacked, f.Size);
                    try { File.Delete(f.Path); } catch { }
                }
            }
            foreach (var f in all) { try { if (f.Path != null) File.Delete(f.Path); } catch { } }
            Log("  드라이브에서 " + FormatMB(got) + " 를 " + seconds.ToString("0") + "초에 받음 (평균 " + (got / 1048576.0 / Math.Max(0.001, seconds)).ToString("0.0") + " MB/s), 맵 파일 " + files + "개 설치, 총 " + sw.Elapsed.TotalSeconds.ToString("0") + "초");
            return failed;
        }

        // ── GitHub 릴리스: maps-N.zip 을 차례로 받아 문서 폴더에 풉니다 (zip 안 경로가 "[ADOFAI CUSTOM]/..." 로 시작) ──
        void InstallMapsFromRelease(string docs)
        {
            var parts = MapParts();
            if (parts.Count == 0) { Log("맵 파일이 없어 건너뜁니다."); return; }
            Directory.CreateDirectory(docs);
            string fullDocs = Path.GetFullPath(docs).TrimEnd('\\') + "\\";
            Log("맵 설치 → " + Path.Combine(docs, MapsFolderName) + " (" + parts.Count + "개 파일, " + FormatMB(parts.Sum(p => p.Size)) + ")");
            int files = 0, bad = 0;

            // 진행 표시: 다운로드(전체 맵 바이트)와 압축 해제를 함께 보여줍니다
            long total = parts.Sum(p => p.Size);
            var got = new long[parts.Count];
            long exDone = 0;
            double speed = 0;
            bool downloading = false;
            string exText = null;
            object st = new object();
            Action refresh = delegate
            {
                string text; long dl, ex;
                lock (st)
                {
                    dl = got.Sum(); ex = exDone;
                    var bits = new List<string>();
                    if (downloading) bits.Add("맵 받는 중  " + FormatMB(dl) + " / " + FormatMB(total) + "  (" + speed.ToString("0.0") + " MB/s)");
                    if (exText != null) bits.Add(exText);
                    text = string.Join("   ·   ", bits.ToArray());
                }
                if (text.Length > 0) SetStep(text, dl + ex, total * 2);
            };
            Func<int, Task<string>> fetch = idx => Task.Factory.StartNew(delegate
            {
                lock (st) downloading = true;
                try
                {
                    return GetAsset(parts[idx], delegate (long d, double mbps) { lock (st) { got[idx] = d; speed = mbps; } refresh(); });
                }
                finally { lock (st) { got[idx] = parts[idx].Size; downloading = false; } refresh(); }
            }, TaskCreationOptions.LongRunning);

            Task<string> pending = fetch(0);
            try
            {
            for (int pi = 0; pi < parts.Count; pi++)
            {
                int i = pi;
                string tag = "[맵 " + (i + 1) + "/" + parts.Count + "] ";
                string path;
                try { path = pending.Result; }
                catch (AggregateException ae) { throw ae.InnerException; }
                // 이 파일을 푸는 동안 다음 파일을 미리 받아 둡니다
                pending = i + 1 < parts.Count ? fetch(i + 1) : null;
                long before = parts.Take(i).Sum(p => p.Size);
                ExtractMaps(path, fullDocs, null, ref files, ref bad, delegate (int k, int n)
                {
                    lock (st)
                    {
                        exText = tag + "압축 푸는 중  " + k + " / " + n;
                        exDone = before + parts[i].Size * k / n;
                    }
                    refresh();
                });
                lock (st) exText = null;
                if (Program.LocalSource == null) { try { File.Delete(path); } catch { } }
                Log("  " + tag + parts[i].Name + " 완료");
            }
            }
            finally
            {
                // 중간에 실패하면 미리 받던 다운로드도 멈춤
                if (pending != null && !pending.IsCompleted)
                {
                    abortDownloads = true;
                    try { pending.Wait(); } catch { }
                    abortDownloads = false;
                }
            }
            Log("  맵 파일 " + files + "개 설치");
            if (bad > 0) throw new Exception("맵 파일 " + bad + "개를 풀지 못했습니다");
        }

        // MAX_PATH(260) 가까이 되는 경로는 \\?\ 접두사를 붙여 Windows 경로 길이 제한을 피합니다.
        static string LongPath(string p)
        {
            if (p.Length < 240 || p.StartsWith(@"\\")) return p;
            return @"\\?\" + p;
        }

        // payload.zip 은 exe 파일 끝에 덧붙여 있습니다 (크기 제한 없이 수 GB 까지 가능).
        // 파일 맨 끝 16바이트: [payload 길이 8바이트][매직 "ADOFAIPK"]
        static readonly byte[] PayloadMagic = Encoding.ASCII.GetBytes("ADOFAIPK");

        static Stream OpenPayload()
        {
            var fs = new FileStream(Application.ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            try
            {
                if (fs.Length < 16) throw new Exception();
                var tail = new byte[16];
                fs.Seek(-16, SeekOrigin.End);
                ReadFully(fs, tail);
                for (int i = 0; i < 8; i++) if (tail[8 + i] != PayloadMagic[i]) throw new Exception();
                long len = BitConverter.ToInt64(tail, 0);
                long start = fs.Length - 16 - len;
                if (len <= 0 || start < 0) throw new Exception();
                return new SubStream(fs, start, len);
            }
            catch
            {
                fs.Dispose();
                throw new Exception("exe 에 설치 데이터가 없습니다. build.ps1 로 다시 빌드하세요.");
            }
        }

        static void ReadFully(Stream s, byte[] buf)
        {
            int off = 0;
            while (off < buf.Length)
            {
                int n = s.Read(buf, off, buf.Length - off);
                if (n <= 0) throw new EndOfStreamException();
                off += n;
            }
        }

        void ReadEntries()
        {
            entries.Add(new ModEntry { Kind = "doorstop", Id = "#doorstop", Required = true });
            entries.Add(new ModEntry { Kind = "umm", Id = "#umm", Required = true });

            var mods = new List<ModEntry>();
            using (var zip = new ZipArchive(OpenModsZip(), ZipArchiveMode.Read))
            {
                foreach (var e in zip.Entries)
                {
                    var parts = e.FullName.Replace('\\', '/').Split('/');
                    if (parts.Length != 3 || parts[0] != "Mods" || !parts[2].Equals("Info.json", StringComparison.OrdinalIgnoreCase)) continue;
                    var info = ParseInfo(ReadAllText(e));
                    if (info == null) continue;
                    info.Folder = parts[1];
                    info.Kind = "mod";
                    mods.Add(info);
                }
            }

            // 의존성 정리: 같이 묶인 모드 Id 로만 연결 ("JALib-1.0.0" 같은 Requirements 형식도 처리)
            var ids = new HashSet<string>(mods.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var m in mods)
            {
                var clean = new List<string>();
                foreach (var d in m.Deps)
                {
                    string id = d;
                    if (!ids.Contains(id) && id.Contains("-")) id = id.Substring(0, id.LastIndexOf('-'));
                    if (ids.Contains(id) && !clean.Contains(id, StringComparer.OrdinalIgnoreCase) && !id.Equals(m.Id, StringComparison.OrdinalIgnoreCase))
                        clean.Add(mods.First(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Id);
                }
                m.Deps = clean;
            }

            // 라이브러리(다른 모드가 필요로 하는 모드)를 먼저, 나머지는 이름순
            var libs = new HashSet<string>(mods.SelectMany(m => m.Deps), StringComparer.OrdinalIgnoreCase);
            entries.AddRange(mods.OrderBy(m => libs.Contains(m.Id) ? 0 : 1).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase));
        }

        static string ReadAllText(ZipArchiveEntry e)
        {
            using (var s = e.Open())
            using (var r = new StreamReader(s, new UTF8Encoding(false), true))
                return r.ReadToEnd();
        }

        static ModEntry ParseInfo(string json)
        {
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json.Trim('\uFEFF', ' ', '\r', '\n', '\t'));
                var m = new ModEntry();
                m.Id = Str(d, "Id");
                if (string.IsNullOrEmpty(m.Id)) return null;
                m.DisplayName = Str(d, "DisplayName");
                if (string.IsNullOrEmpty(m.DisplayName)) m.DisplayName = m.Id;
                m.Version = Str(d, "Version") ?? "?";
                foreach (var key in new[] { "Requirements", "LoadAfter" })
                {
                    object v;
                    if (d.TryGetValue(key, out v) && v is System.Collections.IEnumerable && !(v is string))
                        foreach (var x in (System.Collections.IEnumerable)v)
                            if (x != null && x.ToString().Trim().Length > 0) m.Deps.Add(x.ToString().Trim());
                }
                return m;
            }
            catch { return null; }
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? v.ToString() : null;
        }

        // ───────────────────────── 체크 / 의존성 ─────────────────────────

        void OnItemCheck(object sender, ItemCheckEventArgs e)
        {
            if (suppressCheck) return;
            var item = (ModEntry)modList.Items[e.Index];
            if (item.Required && e.NewValue == CheckState.Unchecked)
            {
                e.NewValue = CheckState.Checked;
                return;
            }
            // ItemCheck 는 값이 바뀌기 전에 불리므로 나머지 연쇄 처리는 직후에 합니다
            BeginInvoke(new Action(delegate { ApplyDependencies(item, e.NewValue == CheckState.Checked); }));
        }

        void ApplyDependencies(ModEntry changed, bool isChecked)
        {
            suppressCheck = true;
            try
            {
                if (isChecked)
                {
                    // 켠 모드가 필요로 하는 모드를 (재귀적으로) 같이 켭니다
                    var stack = new Stack<ModEntry>();
                    stack.Push(changed);
                    while (stack.Count > 0)
                    {
                        var cur = stack.Pop();
                        foreach (var dep in cur.Deps)
                        {
                            int i = IndexOf(dep);
                            if (i >= 0 && !modList.GetItemChecked(i))
                            {
                                modList.SetItemChecked(i, true);
                                Log("'" + cur.DisplayName + "' 에 필요한 '" + dep + "' 도 선택했습니다.");
                                stack.Push((ModEntry)modList.Items[i]);
                            }
                        }
                    }
                }
                else
                {
                    // 끈 모드를 필요로 하는 모드가 켜져 있으면 다시 켭니다
                    var users = Checked().Where(m => m.Deps.Contains(changed.Id, StringComparer.OrdinalIgnoreCase)).Select(m => m.DisplayName).ToList();
                    if (users.Count > 0)
                    {
                        modList.SetItemChecked(IndexOf(changed.Id), true);
                        Log("'" + changed.DisplayName + "' 은(는) " + string.Join(", ", users.ToArray()) + " 에 필요해서 해제할 수 없습니다.");
                    }
                }
            }
            finally { suppressCheck = false; }
        }

        void SetAll(bool value)
        {
            suppressCheck = true;
            for (int i = 0; i < modList.Items.Count; i++)
                modList.SetItemChecked(i, value || ((ModEntry)modList.Items[i]).Required);
            suppressCheck = false;
        }

        int IndexOf(string id)
        {
            for (int i = 0; i < modList.Items.Count; i++)
                if (((ModEntry)modList.Items[i]).Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        List<ModEntry> Checked()
        {
            return modList.CheckedItems.Cast<ModEntry>().ToList();
        }

        // ───────────────────────── 얼불춤 폴더 찾기 ─────────────────────────

        static string FindAdofai()
        {
            var steamRoots = new List<string>();
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var k = hklm.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam") ?? hklm.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                        if (k != null && k.GetValue("InstallPath") != null) steamRoots.Add(k.GetValue("InstallPath").ToString());
                }
                catch { }
            }
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    if (k != null && k.GetValue("SteamPath") != null) steamRoots.Add(k.GetValue("SteamPath").ToString().Replace('/', '\\'));
            }
            catch { }

            var libraries = new List<string>(steamRoots);
            foreach (var root in steamRoots)
            {
                try
                {
                    string vdf = Path.Combine(root, @"steamapps\libraryfolders.vdf");
                    if (!File.Exists(vdf)) continue;
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                }
                catch { }
            }
            foreach (var d in DriveInfo.GetDrives())
            {
                try { if (d.IsReady) libraries.Add(Path.Combine(d.Name, "SteamLibrary")); } catch { }
            }

            foreach (var lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string p = Path.Combine(lib, @"steamapps\common\A Dance of Fire and Ice");
                if (IsGameDir(p)) return p;
            }
            return null;
        }

        static bool IsGameDir(string p)
        {
            return !string.IsNullOrEmpty(p) && File.Exists(Path.Combine(p, GameExe)) && Directory.Exists(Path.Combine(p, GameData));
        }

        void Browse()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "얼불춤(A Dance of Fire and Ice) 폴더를 선택하세요";
                if (Directory.Exists(pathBox.Text)) dlg.SelectedPath = pathBox.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) pathBox.Text = dlg.SelectedPath;
            }
        }

        bool ValidatePath()
        {
            string p = pathBox.Text.Trim();
            bool ok = false;
            if (p.Length == 0) SetStatus("위치가 설정되지 않았습니다.", Color.Firebrick);
            else if (!Directory.Exists(p)) SetStatus("폴더가 존재하지 않습니다.", Color.Firebrick);
            else if (!IsGameDir(p)) SetStatus("선택된 폴더는 얼불춤 폴더가 아닙니다.", Color.Firebrick);
            else
            {
                ok = true;
                var ds = CheckDoorstop(p);
                string info;
                Color color = Color.SeaGreen;
                if (!ds.UmmExists) info = "UMM 미설치 → 같이 설치됩니다";
                else if (ds.IsAssemblyInstalled) { info = "UMM 이 Assembly 방식 → Doorstop 방식으로 설치됩니다"; color = Color.DarkOrange; }
                else if (ds.IsOld) { info = "Doorstop " + ds.Version + " 구버전 → 최신 버전으로 교체됩니다"; color = Color.DarkOrange; }
                else info = "UMM 설치됨, Doorstop " + ds.Version;
                SetStatus("게임을 찾았습니다.  (" + info + ")", color);
            }
            installBtn.Enabled = ok && ready;
            return ok;
        }

        void SetStatus(string s, Color c)
        {
            pathStatus.Text = s;
            pathStatus.ForeColor = c;
        }

        // ───────────────────────── 설치 ─────────────────────────

        void StartInstall()
        {
            if (!ValidatePath()) return;
            if (Process.GetProcessesByName("A Dance of Fire and Ice").Length > 0)
            {
                MessageBox.Show("얼불춤이 실행 중입니다. 게임을 끄고 다시 시도해주세요.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string game = pathBox.Text.Trim();
            if (!CanWrite(game))
            {
                if (IsAdmin())
                {
                    MessageBox.Show("관리자 권한으로도 얼불춤 폴더에 쓸 수 없습니다.\n(읽기 전용 드라이브이거나 보안 프로그램이 막고 있을 수 있습니다)", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                if (MessageBox.Show("현재 권한으로는 얼불춤 폴더에 쓸 수 없습니다.\n관리자 권한으로 다시 실행할까요?", Text,
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    Program.RelaunchAsAdminPath = game;
                    Close();
                }
                return;
            }
            var selected = Checked();
            bool keep = keepSettings.Checked, online = jipperOnline.Checked;
            bool maps = mapsCheck.Enabled && mapsCheck.Checked;
            string docs = DocsDir();

            SetBusy(true);
            progress.Value = 0;
            logBox.Clear();
            Log("설치 위치: " + game);

            Task.Factory.StartNew(delegate
            {
                int ok = 0, idx = 0;
                var failed = new List<string>();
                using (var zip = new ZipArchive(OpenModsZip(), ZipArchiveMode.Read))
                {
                    foreach (var item in selected)
                    {
                        idx++;
                        SetStep("[모드 " + idx + "/" + selected.Count + "] " + (item.Kind == "mod" ? item.DisplayName : item.ToString()) + " 설치 중", idx - 1, selected.Count);
                        try
                        {
                            if (item.Kind == "doorstop") InstallDoorstop(zip, game);
                            else if (item.Kind == "umm") InstallUmm(zip, game, keep);
                            else InstallMod(zip, game, item, keep, online);
                            ok++;
                        }
                        catch (Exception ex)
                        {
                            failed.Add(item.Kind == "mod" ? item.DisplayName : item.ToString());
                            Log("  ✖ 오류: " + ex.Message);
                        }
                    }
                }
                if (maps)
                {
                    try { InstallMaps(docs); }
                    catch (Exception ex) { failed.Add("맵"); Log("  ✖ 맵 설치 오류: " + ex.Message); }
                }
                if (modsZipPath != null && failed.Count == 0) { try { File.Delete(modsZipPath); } catch { } }
                Invoke(new Action(delegate
                {
                    SetBusy(false);
                    playBtn.Enabled = true;
                    SetStep(failed.Count == 0 ? "설치 완료" : "일부 실패", 1, 1);
                    if (failed.Count == 0)
                    {
                        Log("설치 완료! (모드 " + ok + "개" + (maps ? " + 맵" : "") + ")");
                        string mapsDir = Path.Combine(docs, MapsFolderName);
                        // 설치기 창은 숨기고 완료 창만 띄운 뒤, 확인을 누르면 자동 종료
                        Hide();
                        MessageBox.Show("설치가 완료되었습니다.\n얼불춤을 실행한 뒤 Ctrl+F10 으로 모드 매니저를 열 수 있습니다." +
                            (maps ? "\n\n맵: " + mapsDir : "") + (maps && mapsNote != null ? "\n" + mapsNote : ""), "설치 완료", MessageBoxButtons.OK, MessageBoxIcon.Information,
                            MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly);
                        Close();
                    }
                    else
                    {
                        Log("일부 항목 설치 실패: " + string.Join(", ", failed.ToArray()));
                        MessageBox.Show("일부 항목을 설치하지 못했습니다:\n" + string.Join("\n", failed.ToArray()) + "\n\n자세한 내용은 아래 로그를 확인하세요.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }));
            });
        }

        // 게임 폴더, Mods, UMM 폴더에 실제로 파일을 만들어 보고 쓰기 가능 여부를 판단합니다
        static bool CanWrite(string game)
        {
            foreach (var dir in new[] { game, Path.Combine(game, "Mods"), Path.Combine(game, GameData + @"\Managed") })
            {
                if (!Directory.Exists(dir)) continue;
                string probe = Path.Combine(dir, ".adofai_installer_write_test_" + Guid.NewGuid().ToString("N"));
                try
                {
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                }
                catch (UnauthorizedAccessException) { return false; }
                catch (IOException) { return false; }
            }
            return true;
        }

        static bool IsAdmin()
        {
            try
            {
                return new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        void SetBusy(bool busy)
        {
            installBtn.Enabled = browseBtn.Enabled = modList.Enabled = allBtn.Enabled = noneBtn.Enabled =
                keepSettings.Enabled = jipperOnline.Enabled = pathBox.Enabled = !busy;
            mapsCheck.Enabled = !busy && MapParts().Count > 0;
            UseWaitCursor = busy;
        }

        // ── Doorstop: 지퍼 리소스팩 설치기와 같은 방식 ──
        // 구버전 판정: winhttp.dll FileVersion < 4.4.0.0
        // 설치 필요: UMM 없음 / UMM 이 Assembly 방식(winhttp.dll 없음) / Doorstop 구버전
        // 최신 버전: NeighTools/UnityDoorstop releases/latest → 실패 시 releases 목록의 첫 태그
        // 다운로드: doorstop_win_release_{태그에서 v 제거}.zip, 게임 exe 비트에 맞춰 x64/x86 winhttp.dll
        // (지퍼 설치기와 달리 GitHub 접속이 안 되면 내장 Doorstop 으로 설치합니다)
        static readonly Version MinDoorstop = new Version(4, 4, 0, 0);
        const string DoorstopApi = "https://api.github.com/repos/NeighTools/UnityDoorstop/releases";
        const string DoorstopDl = "https://github.com/NeighTools/UnityDoorstop/releases/download/";

        class DoorstopStatus
        {
            public bool UmmExists, DoorstopExists, IsAssemblyInstalled, IsOld;
            public string Version;
            public bool NeedInstall { get { return !(UmmExists && !IsAssemblyInstalled && !IsOld); } }
        }

        static DoorstopStatus CheckDoorstop(string game)
        {
            var s = new DoorstopStatus();
            s.UmmExists = File.Exists(Path.Combine(game, GameData + @"\Managed\UnityModManager\UnityModManager.dll"));
            string dll = Path.Combine(game, "winhttp.dll");
            s.DoorstopExists = File.Exists(dll);
            if (s.UmmExists && !s.DoorstopExists) s.IsAssemblyInstalled = true;
            if (s.DoorstopExists)
            {
                s.Version = FileVer(dll);
                Version v;
                s.IsOld = !Version.TryParse(s.Version, out v) || v < MinDoorstop;
            }
            return s;
        }

        void InstallDoorstop(ZipArchive zip, string game)
        {
            var status = CheckDoorstop(game);
            if (!status.NeedInstall)
            {
                Log("Doorstop " + status.Version + " 사용 중 (4.4.0 이상) → 그대로 둡니다.");
                return;
            }
            if (status.IsAssemblyInstalled) Log("UMM 이 Assembly 방식으로 설치되어 있어 Doorstop 방식으로 설치합니다.");
            else if (status.IsOld) Log("Doorstop " + status.Version + " 은(는) 구버전이라 교체합니다.");

            string dst = Path.Combine(game, "winhttp.dll");
            string iniPath = Path.Combine(game, "doorstop_config.ini");
            byte[] dll = null;

            Log("Check Doorstop Latest Version...");
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                string tag;
                try
                {
                    using (var wc = NewClient()) tag = ReadTag(wc.DownloadString(DoorstopApi + "/latest"), false);
                }
                catch
                {
                    using (var wc = NewClient()) tag = ReadTag(wc.DownloadString(DoorstopApi), true);
                }
                Log("  Latest Version is " + tag);

                byte[] zipData;
                using (var wc = NewClient())
                    zipData = wc.DownloadData(DoorstopDl + tag + "/doorstop_win_release_" + tag.TrimStart('v') + ".zip");

                bool x64 = UnmanagedDllIs64Bit(Path.Combine(game, GameExe));
                Log("  Program is " + (x64 ? "64" : "32") + " bit");
                using (var dz = new ZipArchive(new MemoryStream(zipData), ZipArchiveMode.Read))
                {
                    string want = (x64 ? "x64" : "x86") + "/winhttp.dll";
                    var e = dz.Entries.FirstOrDefault(x => x.FullName.Replace('\\', '/').EndsWith(want, StringComparison.OrdinalIgnoreCase));
                    if (e == null) throw new Exception("zip 안에 " + want + " 이 없습니다");
                    using (var s = e.Open()) { var ms = new MemoryStream(); s.CopyTo(ms); dll = ms.ToArray(); }
                }
            }
            catch (Exception ex)
            {
                Log("  GitHub 에서 받지 못했습니다(" + ex.Message + ") → 내장 Doorstop 으로 설치합니다.");
                var be = zip.GetEntry("Game/winhttp.dll");
                if (be == null) throw new Exception("내장 Doorstop 파일이 없습니다.");
                using (var s = be.Open()) { var ms = new MemoryStream(); s.CopyTo(ms); dll = ms.ToArray(); }
            }

            if (File.Exists(dst)) { File.SetAttributes(dst, FileAttributes.Normal); File.Delete(dst); }
            if (File.Exists(iniPath))
            {
                if (!File.ReadAllText(iniPath).Contains("UnityModManager")) File.Copy(iniPath, iniPath + ".bak", true);
                File.Delete(iniPath);
            }
            File.WriteAllBytes(dst, dll);

            var ini = zip.GetEntry("Game/doorstop_config.ini");
            if (ini != null) ini.ExtractToFile(iniPath, true);
            else File.WriteAllText(iniPath, "[General]\r\nenabled = true\r\ntarget_assembly = A Dance of Fire and Ice_Data\\Managed\\UnityModManager\\UnityModManager.dll\r\n");
            Log("  Apply Complete Doorstop (winhttp.dll " + FileVer(dst) + ")");
        }

        // releases/latest 는 객체, releases 는 배열 → 첫 번째 tag_name. 지퍼 설치기처럼 태그 문자를 검증합니다.
        static string ReadTag(string json, bool isArray)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> obj;
            if (isArray)
            {
                var arr = js.Deserialize<object[]>(json);
                if (arr == null || arr.Length == 0) throw new InvalidDataException("No releases were found.");
                obj = arr[0] as Dictionary<string, object>;
            }
            else obj = js.Deserialize<Dictionary<string, object>>(json);
            string tag = obj != null ? Str(obj, "tag_name") : null;
            if (string.IsNullOrWhiteSpace(tag) || tag.Length > 64) throw new InvalidDataException("The release tag is invalid.");
            foreach (char c in tag)
                if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_') throw new InvalidDataException("The release tag contains invalid characters.");
            return tag;
        }

        // PE 헤더의 Machine 값으로 비트 판정 (0x8664 = x64, 0x200 = IA64). 실패하면 32비트로 봅니다.
        bool UnmanagedDllIs64Bit(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                {
                    fs.Seek(60, SeekOrigin.Begin);
                    fs.Seek(br.ReadInt32(), SeekOrigin.Begin);
                    if (br.ReadUInt32() != 0x4550) throw new Exception("Can't find PE header");
                    ushort machine = br.ReadUInt16();
                    return machine == 0x8664 || machine == 0x200;
                }
            }
            catch (Exception ex)
            {
                Log("  Unable to determine the bitness of " + path + " (" + ex.Message + ")");
                return false;
            }
        }

        void InstallUmm(ZipArchive zip, string game, bool keep)
        {
            Log("Unity Mod Manager 설치 중...");
            int n = ExtractPrefix(zip, "Game/" + GameData + "/Managed/UnityModManager/",
                Path.Combine(game, GameData + @"\Managed\UnityModManager"), keep, null);
            Directory.CreateDirectory(Path.Combine(game, "Mods"));
            Log("  파일 " + n + "개");
        }

        void InstallMod(ZipArchive zip, string game, ModEntry mod, bool keep, bool online)
        {
            Log(mod.DisplayName + " v" + mod.Version + " 설치 중...");
            string modsDir = Path.Combine(game, "Mods");
            Directory.CreateDirectory(modsDir);

            // 같은 Id 의 모드가 다른 폴더 이름으로 이미 있으면 그 폴더에 덮어씁니다
            string target = FindInstalledModFolder(modsDir, mod.Id) ?? Path.Combine(modsDir, mod.Folder);
            if (!Path.GetFileName(target).Equals(mod.Folder, StringComparison.OrdinalIgnoreCase))
                Log("  이미 설치된 폴더에 업데이트 → Mods\\" + Path.GetFileName(target));

            if (online && mod.Id.Equals("JipperResourcePack", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    InstallJipperOnline(target, keep);
                    return;
                }
                catch (Exception ex)
                {
                    Log("  GitHub 다운로드 실패(" + ex.Message + ") → 내장 버전으로 설치합니다.");
                }
            }

            int n = ExtractPrefix(zip, "Mods/" + mod.Folder + "/", target, keep, null);
            Log("  파일 " + n + "개");

            // GitHub 릴리스에서 받는 모드: 내장 버전(내 설정 포함)을 깐 뒤, 더 새 버전이 있으면 덮어씀
            string[] gh;
            if (GitHubMods.TryGetValue(mod.Id, out gh))
            {
                try { InstallGitHubLatest(mod, gh[0], gh[1], target); }
                catch (Exception ex) { Log("  GitHub 최신 버전 확인 실패(" + ex.Message + ") → 내장 버전 v" + mod.Version + " 사용"); }
            }
        }

        // 설치할 때 GitHub 최신 릴리스를 확인하는 모드: Id → { 저장소, 릴리스 파일 이름 형식({0} = 버전) }
        static readonly Dictionary<string, string[]> GitHubMods = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "TabeopMacro", new[] { "mj0284/Adofai-macro", "TabeopMacro-{0}.zip" } },
        };

        // github.com/<저장소>/releases/latest 가 넘겨주는 주소(.../releases/tag/v3.0.7)에서 태그를 읽습니다.
        // GitHub API 가 아니라서 PC방처럼 IP 하나를 같이 써도 시간당 60회 제한에 걸리지 않습니다.
        static string LatestTag(string repo)
        {
            var req = (HttpWebRequest)WebRequest.Create("https://github.com/" + repo + "/releases/latest");
            req.Method = "HEAD";
            req.AllowAutoRedirect = false;
            req.UserAgent = "AdofaiSetting";
            req.Timeout = 15000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                var m = Regex.Match(resp.Headers["Location"] ?? "", @"/releases/tag/([A-Za-z0-9._-]+)$");
                if (!m.Success) throw new Exception("최신 릴리스를 찾지 못했습니다");
                return m.Groups[1].Value;
            }
        }

        void InstallGitHubLatest(ModEntry mod, string repo, string assetFormat, string target)
        {
            string tag = LatestTag(repo);
            string ver = tag.TrimStart('v', 'V');
            if (CompareVersion(ver, mod.Version) <= 0) { Log("  GitHub 최신 " + tag + " = 내장 버전"); return; }
            Log("  GitHub 최신 " + tag + " 받는 중...");
            byte[] data;
            try
            {
                using (var wc = NewClient())
                    data = wc.DownloadData("https://github.com/" + repo + "/releases/download/" + tag + "/" + Uri.EscapeDataString(string.Format(assetFormat, ver)));
            }
            catch (WebException)
            {
                // 릴리스 파일 이름 형식이 바뀐 경우: API 로 zip 파일을 찾음 (요청 수 제한이 있어 예비용)
                string url;
                using (var wc = NewClient())
                {
                    var m = Regex.Match(wc.DownloadString("https://api.github.com/repos/" + repo + "/releases/tags/" + tag),
                        "\"browser_download_url\"\\s*:\\s*\"([^\"]+\\.zip)\"");
                    if (!m.Success) throw new Exception("릴리스에 zip 파일이 없습니다");
                    url = m.Groups[1].Value;
                }
                using (var wc = NewClient()) data = wc.DownloadData(url);
            }
            using (var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read))
            {
                // zip 안에서 Info.json 이 있는 가장 얕은 폴더를 모드 루트로 봅니다
                var info = zip.Entries
                    .Where(e => Path.GetFileName(e.FullName).Equals("Info.json", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => e.FullName.Count(c => c == '/' || c == '\\'))
                    .FirstOrDefault();
                if (info == null) throw new Exception("zip 안에 Info.json 이 없습니다");
                using (var r = new StreamReader(info.Open(), Encoding.UTF8))
                {
                    var pi = ParseInfo(r.ReadToEnd());
                    if (pi == null || !pi.Id.Equals(mod.Id, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("다른 모드의 파일입니다 (" + (pi == null ? "?" : pi.Id) + ")");
                }
                string root = info.FullName.Replace('\\', '/');
                root = root.Substring(0, root.Length - Path.GetFileName(root).Length);
                int n = ExtractPrefix(zip, root, target, true, null);
                Log("  파일 " + n + "개 (GitHub " + tag + " 로 업데이트)");
            }
        }

        void InstallJipperOnline(string target, bool keep)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            string tag;
            using (var wc = NewClient())
            {
                var m = Regex.Match(wc.DownloadString(JipperApi), "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
                if (!m.Success) throw new Exception("최신 버전 정보를 읽지 못했습니다");
                tag = m.Groups[1].Value;
            }
            Log("  GitHub 최신 버전 " + tag + " 다운로드 중...");
            byte[] data;
            using (var wc = NewClient()) data = wc.DownloadData(JipperDl + tag + "/JipperResourcePack.zip");

            using (var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read))
            {
                // zip 안에서 Info.json 이 있는 가장 얕은 폴더를 모드 루트로 봅니다
                var info = zip.Entries
                    .Where(e => Path.GetFileName(e.FullName).Equals("Info.json", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => e.FullName.Count(c => c == '/' || c == '\\'))
                    .FirstOrDefault();
                if (info == null) throw new Exception("zip 안에 Info.json 이 없습니다");
                string root = info.FullName.Replace('\\', '/');
                root = root.Substring(0, root.Length - Path.GetFileName(root).Length);
                int n = ExtractPrefix(zip, root, target, keep, null);
                Log("  파일 " + n + "개 (GitHub " + tag + ")");
            }
        }

        static WebClient NewClient()
        {
            var wc = new WebClient();
            wc.Headers[HttpRequestHeader.UserAgent] = "AdofaiModInstaller";
            wc.Encoding = Encoding.UTF8;
            return wc;
        }

        static string FindInstalledModFolder(string modsDir, string id)
        {
            if (!Directory.Exists(modsDir)) return null;
            foreach (var dir in Directory.GetDirectories(modsDir))
            {
                try
                {
                    var f = Directory.GetFiles(dir, "*.json").FirstOrDefault(x => Path.GetFileName(x).Equals("Info.json", StringComparison.OrdinalIgnoreCase));
                    if (f == null) continue;
                    var info = ParseInfo(File.ReadAllText(f, Encoding.UTF8));
                    if (info != null && info.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return dir;
                }
                catch { }
            }
            return null;
        }

        static readonly Regex SettingsFile = new Regex(
            @"(^|/)UserData/|settings|(^|/)params\.xml$|(^|/)config\.xml$|keycodes\.json$|keycount\.dat$",
            RegexOptions.IgnoreCase);

        int ExtractPrefix(ZipArchive zip, string prefix, string targetDir, bool keepSettings, Func<string, bool> skip)
        {
            int count = 0;
            string fullTarget = Path.GetFullPath(targetDir).TrimEnd('\\') + "\\";
            foreach (var e in zip.Entries)
            {
                string name = e.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = name.Substring(prefix.Length);
                if (rel.Length == 0) continue;
                if (skip != null && skip(rel)) continue;

                string dst = Path.GetFullPath(Path.Combine(targetDir, rel.Replace('/', '\\')));
                if (!dst.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase)) continue; // zip 경로 탈출 방지

                if (name.EndsWith("/")) { Directory.CreateDirectory(dst); continue; }
                if (keepSettings && File.Exists(dst) && SettingsFile.IsMatch(rel)) continue;

                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                try { e.ExtractToFile(dst, true); }
                catch (IOException)
                {
                    // 잠긴 파일이면 읽기 전용 속성 해제 후 한 번 더
                    if (File.Exists(dst)) File.SetAttributes(dst, FileAttributes.Normal);
                    e.ExtractToFile(dst, true);
                }
                count++;
            }
            return count;
        }

        static string FileVer(string path)
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.FileVersion ?? "0";
        }

        static int CompareVersion(string a, string b)
        {
            Version va, vb;
            if (!Version.TryParse(Regex.Match(a ?? "", @"[\d.]+").Value.Trim('.'), out va)) va = new Version(0, 0);
            if (!Version.TryParse(Regex.Match(b ?? "", @"[\d.]+").Value.Trim('.'), out vb)) vb = new Version(0, 0);
            return va.CompareTo(vb);
        }

        void LaunchGame()
        {
            try
            {
                string appid = "977950";
                string f = Path.Combine(pathBox.Text.Trim(), "steam_appid.txt");
                if (File.Exists(f)) appid = File.ReadAllText(f).Trim();
                Process.Start("steam://rungameid/" + appid);
            }
            catch (Exception ex) { Log("게임 실행 실패: " + ex.Message); }
        }

        public static string SilentInstall(string game)
        {
            var f = new InstallerForm();
            if (!IsGameDir(game)) throw new Exception("얼불춤 폴더가 아닙니다: " + game);
            f.PrepareData(!f.HasPayload());
            f.ReadEntries();
            int failed = 0;
            using (var zip = new ZipArchive(f.OpenModsZip(), ZipArchiveMode.Read))
            {
                foreach (var item in f.entries)
                {
                    try
                    {
                        if (item.Kind == "doorstop") f.InstallDoorstop(zip, game);
                        else if (item.Kind == "umm") f.InstallUmm(zip, game, true);
                        else f.InstallMod(zip, game, item, true, true);
                    }
                    catch (Exception ex) { failed++; f.Log("  ✖ 오류: " + ex.Message); }
                }
            }
            if (!Program.NoMaps)
            {
                try { f.InstallMaps(DocsDir()); }
                catch (Exception ex) { failed++; f.Log("  ✖ 맵 설치 오류: " + ex.Message); }
            }
            f.Log(failed == 0 ? "설치 완료!" : "실패 " + failed + "개");
            lock (f.logText) return f.logText.ToString();
        }

        // 여러 스레드(동시 다운로드)에서 불러도 안전하게: 텍스트는 버퍼에 모으고, 창이 있으면 UI 스레드에서 표시
        readonly StringBuilder logText = new StringBuilder();

        void Log(string s)
        {
            lock (logText) logText.AppendLine(s);
            if (!IsHandleCreated) return; // --silent 모드 (창 없음)
            if (InvokeRequired) { BeginInvoke(new Action<string>(AppendLogBox), s); return; }
            AppendLogBox(s);
        }

        void AppendLogBox(string s)
        {
            logBox.AppendText(s + Environment.NewLine);
        }
    }
}
