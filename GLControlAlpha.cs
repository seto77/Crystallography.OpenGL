#region using
using OpenTK.Graphics.OpenGL;
using OpenTK.GLControl;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics; // 260420Cl 追加 静的コンストラクタでの例外ログ出力用
using System.Drawing;
using System.IO; // 261209Cl 追加: PPLL・DDP の準備中の強制終了を次の起動で見つける印のファイル
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Col4 = OpenTK.Mathematics.Color4;
using Mat4d = OpenTK.Mathematics.Matrix4d;
using Mat4f = OpenTK.Mathematics.Matrix4;
using Vec2d = OpenTK.Mathematics.Vector2d;
using Vec3d = OpenTK.Mathematics.Vector3d;
using Vec3f = OpenTK.Mathematics.Vector3;
using OpenTK.Mathematics;
using static Crystallography.Localization; // 260621Cl 追加: コード側多言語化 Loc() (§2.5, OpenGL は Controls.CodeLocalizer 非参照のため個別実装)
#endregion

namespace Crystallography.OpenGL;

//public unsafe partial class GLControlAlpha : UserControl // 261111Cl 変更前: 下の BufferSubData の (IntPtr)(&zero) 1 か所のためだけに unsafe だった
public partial class GLControlAlpha : UserControl // 261111Cl 変更: OpenTK の ref 版 BufferSubData に替えて unsafe を外した
{
    private sealed class ProgramLocations
    {
        internal int ViewportSize { get; init; }
        internal int EyePosition { get; init; }
        internal int LightPosition { get; init; }
        internal int ViewMatrix { get; init; }
        internal int ProjMatrix { get; init; }
        internal int WorldMatrix { get; init; }
        internal int BackgroundColor { get; init; }
        internal int DepthCueingEnabled { get; init; }
        internal int DepthCueingFar { get; init; }
        internal int DepthCueingNear { get; init; }
        internal int DepthTexture { get; init; } // (260319Ch) PPLL text overlay samples the mesh prepass depth at the label anchor point
        internal int UseAnchorVisibility { get; init; } // (260319Ch) Enable whole-label visibility from the anchor point instead of per-fragment depth clipping
        internal int DepthBlenderTexture { get; init; } // (260319Ch) DDP ping-pong depth interval texture
        internal int FrontBlenderTexture { get; init; } // (260319Ch) DDP front accumulation / final composite texture
        internal int BackBlenderTexture { get; init; } // (260319Ch) DDP back accumulation / final composite texture
        internal int SceneTexture { get; init; } // (260319Ch) Post FXAA samples the already rendered scene color
    }

    #region static な property, field. OpengGLのバージョン関連
    /// <summary>OpenGLを無効にするか。 Versionチェックが出来ないときなどに、Trueになる。</summary>
    public static bool DisablingOpenGL { get; set; }

    /// <summary>261209Cl 追加 (ReciPro issue #75): 最初に GLControlAlpha に触れる前に AppContext.SetSwitch(DisableOpenGLSwitch, true) としておくと、
    /// 静的初期化は GL のコンテキストを作って版を調べることをせず、DisablingOpenGL = true にする (環境変数 CRYSTALLOGRAPHY_DISABLE_OPENGL=1 と同じ)。
    /// const なので、参照しても静的初期化は走らない。環境変数と違い子プロセス (言語切替の再起動など) へは引き継がれない</summary>
    public const string DisableOpenGLSwitch = "Crystallography.OpenGL.Disable";

    /// <summary>動作しているOpenGLのバージョン (3桁整数, 430など)</summary>
    public static int Version { get; }

    /// <summary>動作しているOpenGLのバージョン (文字列, 4.3.0など)</summary>
    public static string VersionStr => $"{Version / 100}.{Version / 10 % 10}.{Version % 10}";

    /// <summary>Z-sortのために最低必要なOpenGLのバージョン (3桁整数, 410など)</summary>
    public static int VersionForZsort { get; } = 410; // (260319Ch) 共通描画パスの下限を OpenGL 4.1 core に引き上げる
    /// <summary>Z-sortのために最低必要なOpenGLのバージョン (文字列, 4.1.0など)</summary>
    public static string VersionForZsortStr => $"{VersionForZsort / 100}.{VersionForZsort / 10 % 10}.{VersionForZsort % 10}";
    /// <summary>Z-sortの条件を満たしているか</summary>
    public static bool ZsortEnabled => VersionForZsort <= Version;

    /// <summary>PPLLのために最低必要なOpenGLのバージョン (3桁整数, 430など)</summary>
    public static int VersionForPpll { get; } = 430;
    /// <summary>PPLLのために最低必要なOpenGLのバージョン (文字列, 4.3.0など) (261230Cl 訂正)</summary>
    public static string VersionForPpllStr => $"{VersionForPpll / 100}.{VersionForPpll / 10 % 10}.{VersionForPpll % 10}";

    /// <summary>PPLLのバージョンを満たしているか.</summary>
    //public static bool PpllEnabled => VersionForPpll <= Version; // 261209Cl 変更前
    public static bool PpllEnabled => VersionForPpll <= Version && !ppllBlockedByCrashGuard; // 261209Cl 変更: 前の起動が PPLL の準備中に落ちていたら使わない (CrashGuardDirectory)

    /// <summary>DDPのために最低必要なOpenGLのバージョン (3桁整数, 410など)</summary>
    public static int VersionForDdp { get; } = 410; // (260319Ch) Dual depth peeling は draw-buffers blend を使う 4.1 core を前提とする
    public static string VersionForDdpStr => $"{VersionForDdp / 100}.{VersionForDdp / 10 % 10}.{VersionForDdp % 10}";
    //public static bool DdpEnabled => VersionForDdp <= Version; // 261209Cl 変更前
    public static bool DdpEnabled => VersionForDdp <= Version && !ddpBlockedByCrashGuard; // 261209Cl 変更: PPLL と同じく、準備中に落ちていたら使わない

    private static readonly System.Version VersionForZsortApi = new(4, 1); // (260319Ch) 通常描画は 4.1 core context を要求
    private static readonly System.Version VersionForDdpApi = new(4, 1); // (260319Ch) DDP も 4.1 core context で動かす
    private static readonly System.Version VersionForPpllApi = new(4, 3); // (260319Ch) Ppll は SSBO / atomic counter のため 4.3 を維持

    #region 261209Cl 追加 (ReciPro issue #75): PPLL・DDP の準備中の強制終了を次の起動で見つけ、その方式を止める
    // ドライバの中のアクセス違反などは .NET の例外にならず、エラーの窓も出さずにプロセスが消える (Surface Laptop 3 の Radeon Vega 9 で回折シミュレータを開くと落ちた件の疑い)。
    // そこで PPLL・DDP の部品を作る段と、最初の 1 枚を描く段 (大きさの資源の確保を含む) に入る前に、印のファイルへ段の名前を書き、済んだら消す。
    // 正常な終了 (ProcessExit) でも消すので、印が残るのはプロセスが途中で消えたとき (落ちた・固まって強制終了された) だけ。
    // 次の起動で残った印を見つけたら、その方式をこの GPU とドライバでは使わない (PpllEnabled・DdpEnabled が false になり、部品は ZSORT で作られる)。
    // ドライバ (WMI の名前と版) が変わったら、止めた記録を捨てて試し直す

    /// <summary>261209Cl 追加: 印のファイルを置くフォルダー。ホストが PPLL・DDP の部品を作る前に設定する (null なら印を使わない)。
    /// 設定したときに前の起動の印を調べ、<see cref="CrashGuardTrippedStage"/>・PpllEnabled・DdpEnabled に反映する</summary>
    public static string CrashGuardDirectory
    {
        get => crashGuardDirectory;
        set
        {
            crashGuardDirectory = value;
            loadCrashGuard();
        }
    }
    private static string crashGuardDirectory;

    /// <summary>261209Cl 追加: 前の起動が PPLL・DDP の準備中に終わっていたときの段 (例 "PPLL: compile shaders")。ホストが利用者に知らせるのに使う。無ければ null</summary>
    public static string CrashGuardTrippedStage { get; private set; }

    private static bool ppllBlockedByCrashGuard, ddpBlockedByCrashGuard;
    private static bool crashGuardExitHooked;
    private bool crashGuardFirstFrameDone; // この部品で最初の 1 枚を描き終えたか

    private static string crashGuardRunningPath => Path.Combine(crashGuardDirectory, $"GLCrashGuard.running.{Environment.ProcessId}.txt");
    private static string crashGuardBlockedPath => Path.Combine(crashGuardDirectory, "GLCrashGuard.blocked.txt");
    private static string crashGuardDriver = ""; // "driver=" + WMI の GPU の名前と版 (列挙の順に左右されないよう並べる)。loadCrashGuard で決める

    /// <summary>261209Cl 追加: 前の起動の印を調べる。止めた方式の記録 (GLCrashGuard.blocked.txt) は 1 行目がドライバ、以下に止めた方式と経緯。
    /// 印 (GLCrashGuard.running.&lt;pid&gt;.txt) は 1 行目が方式と段、2 行目が印を書いたときのドライバ</summary>
    private static void loadCrashGuard()
    {
        ppllBlockedByCrashGuard = ddpBlockedByCrashGuard = false;
        CrashGuardTrippedStage = null;
        if (crashGuardDirectory == null || DisablingOpenGL) // GL を使わない起動ではドライバを調べていないので、記録には触らない
            return;
        try
        {
            crashGuardDriver = "driver=" + string.Join(" / ", GraphicsInfo.Select(g => $"{g.Product} {g.Version}").Order(StringComparer.Ordinal));
            var driverKnown = GraphicsInfo.Count > 0; // WMI で調べられなかったときは、ドライバが変わったとは判断しない
            var blocked = File.Exists(crashGuardBlockedPath) ? File.ReadAllLines(crashGuardBlockedPath).ToList() : [];
            var driverChanged = driverKnown && blocked.Count > 0 && blocked[0] != crashGuardDriver;
            if (driverChanged)
                blocked.Clear(); // ドライバか GPU が変わった: 試し直す
            string tripped = null;
            var adopted = new List<string>();
            foreach (var path in Directory.GetFiles(crashGuardDirectory, "GLCrashGuard.running.*.txt"))
                try
                {
                    // 同時に動いている別の ReciPro が書いている印は、落ちた印ではない (pid が同じ名前のプロセスとして生きていれば飛ばす。
                    //  無い・別の名前 (pid の再利用)・調べられない (権限など) なら、書いたプロセスはもう無い)
                    if (int.TryParse(Path.GetFileNameWithoutExtension(path).Split('.').Last(), out var pid) && pid != Environment.ProcessId)
                    {
                        var alive = false;
                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            using var me = Process.GetCurrentProcess();
                            alive = p.ProcessName == me.ProcessName;
                        }
                        catch (Exception) { }
                        if (alive)
                            continue;
                    }
                    var lines = File.ReadAllLines(path);
                    adopted.Add(path);
                    var stage = lines.Length > 0 ? lines[0].Trim() : "";
                    var mode = stage.StartsWith(nameof(FragShaders.PPLL) + ":") ? nameof(FragShaders.PPLL) :
                        stage.StartsWith(nameof(FragShaders.DDP) + ":") ? nameof(FragShaders.DDP) : null;
                    if (mode == null || (driverKnown && lines.Length > 1 && lines[1] != crashGuardDriver))
                        continue; // 印が壊れている (印を書く途中で終わった)、または更新する前のドライバでの出来事: 止めない
                    if (blocked.Count == 0)
                        blocked.Add(crashGuardDriver);
                    if (!blocked.Contains(mode))
                        blocked.Add(mode);
                    blocked.Add($"# {DateTime.Now:yyyy-MM-dd HH:mm:ss} the previous run ended during \"{stage}\"");
                    tripped ??= stage;
                }
                catch (Exception e) { Debug.WriteLine($"GLControlAlpha: crash guard marker {path} could not be read: {e.Message}"); } // 1 つの印の失敗で、ほかの記録を失わない

            ppllBlockedByCrashGuard = blocked.Contains(nameof(FragShaders.PPLL));
            ddpBlockedByCrashGuard = blocked.Contains(nameof(FragShaders.DDP));
            // 止めた記録を先に書き、それから取り込んだ印を消す (書けなければ印は残り、次の起動でもう一度取り込む)。
            //  記録を消すのはドライバが変わったときだけ (同時に起動した別の ReciPro が書いたばかりの記録を消さない)
            if (tripped != null || driverChanged)
            {
                if (blocked.Count > 0)
                    File.WriteAllLines(crashGuardBlockedPath, blocked);
                else
                    File.Delete(crashGuardBlockedPath);
            }
            foreach (var path in adopted)
                File.Delete(path);
            CrashGuardTrippedStage = tripped; // 記録できたときだけ知らせる
        }
        catch (Exception e) { Debug.WriteLine($"GLControlAlpha: crash guard could not be read: {e.Message}"); } // 印の読み書きの失敗で起動を止めない

        if (!crashGuardExitHooked)
        {
            crashGuardExitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { File.Delete(crashGuardRunningPath); } catch { } }; // 正常な終了では印を残さない
        }
    }

    /// <summary>261209Cl 追加: 段に入る前に印へ段の名前を書く (stage が null なら印を消す)。PPLL・DDP の部品だけ。RECIPRO_GLDIAG のログにも段を残す (こちらは ZSORT も)</summary>
    private void crashGuardMark(string stage)
    {
        if (_glLog)
            OpenTK.GLControl.GLDebugLog.Log("GL_STAGE", $"{FragShader} #{CacheKey}", stage ?? "done");
        if (crashGuardDirectory == null || FragShader == FragShaders.ZSORT)
            return;
        try
        {
            if (stage == null)
                File.Delete(crashGuardRunningPath);
            else
                File.WriteAllText(crashGuardRunningPath, $"{FragShader}: {stage}{Environment.NewLine}{crashGuardDriver}"); // 2 行目は印を書いたときのドライバ (更新の前の落ちを新しいドライバのせいにしない)
        }
        catch (Exception e) { Debug.WriteLine($"GLControlAlpha: crash guard could not be written: {e.Message}"); } // 印の失敗で描画を止めない
    }
    #endregion

    private static int N = 0;
    private static int CacheKeySeed = 0; // (260319Ch) TextObject cache を GL context ごとに分離するための連番

    #endregion

    #region フィールド
    private Mat4f m4id = Mat4f.Identity;
    private readonly int CounterBuffer = 0;
    private readonly int LinkedListBuffer = 1;
    private readonly uint[] buffers = [0, 0];
    private uint headPtrTex = 0, clearBuf = 0, textDepthTex = 0, postProcessColorTex = 0; // (260319Ch) Post FXAA keeps a copy of the fully rendered scene
    private int postProcessTextureWidth = 0, postProcessTextureHeight = 0; // (260319Ch) FXAA texture follows the current viewport size instead of the MaxWidth/MaxHeight budget
    private int textDepthFbo = 0; // 260319Cl depth-only FBO: prepass renders directly into textDepthTex, avoiding unreliable CopyTexSubImage2D for depth
    private readonly int[] ddpFramebuffers = [0, 0];
    private readonly uint[] ddpDepthTextures = [0, 0];
    private uint ddpFrontBlenderTexture = 0, ddpBackBlenderTexture = 0;
    private int ddpQuery = 0;
    /// <summary>261209Cl 追加 (ReciPro issue #75): MaxWidth・MaxHeight・NodeCoefficient で大きさが決まる PPLL・DDP の資源を、次の Render で (作り直して) 作る</summary>
    private bool sizedResourcesStale = true;

    private Clip Clip = null;
    private readonly List<GLObject> glObjects = [];
    private readonly GLObject quad = null;
    // 260717Cl 追加: program ごとの fullscreen quad バッファ (毎フレーム再生成によるリーク防止)。
    // control 破棄時は GL context ごと破棄されるため個別解放はしない (Dispose を実装する場合は全 entry の削除が必要)
    private readonly Dictionary<int, (int VBO, int VAO, int EBO)> quadBuffers = [];
    private readonly Action renderAction;
    private bool renderingForBitmapCapture = false; // (260523Ch) GenerateBitmap 用の再描画では SwapBuffers せず back buffer を直接読む
    private readonly Dictionary<int, ProgramLocations> programLocations = []; // (260319Ch) ZSORT は mesh/text の 2 program を持てるようにする
    private int passPpll1Index = 0;
    private int passPpll2Index = 0;
    private int passNormalIndex = 0; // 261231Cl 復活 (261230Cl に無効化): PPLL で、不透明な物体の深さを先に書くときに使う
    private int passPpllTextIndex = 0; // (260319Ch) PPLL text は linked-list を再合成して半透明遮蔽を反映する
    private int passDdpInitIndex = 0;
    private int passDdpPeelIndex = 0;
    private int passDdpCompositeIndex = 0;

    private GLControl glControl;// = new GLControl();
    private readonly Graphics glControlGraphics;

    private static readonly DrawBuffersEnum[] ddpDepthDrawBuffers = [DrawBuffersEnum.ColorAttachment0];
    private static readonly DrawBuffersEnum[] ddpPeelDrawBuffers = [DrawBuffersEnum.ColorAttachment0, DrawBuffersEnum.ColorAttachment1, DrawBuffersEnum.ColorAttachment2];
    #endregion フィールド

    #region Enum
    public enum ProjectionModes { Perspective, Orhographic }
    public enum RotationModes { Object, View, Light }
    public enum TranslatingModes { Object, View }
    public enum PostAntiAliasingModes { None, FXAA } // (260319Ch) True MSAA is difficult for OIT paths, so allow a post AA fallback
    public enum FragShaders {
        /// <summary>Per-Pixel Linked List (PPLL)</summary>
        PPLL,
        /// <summary>Object-level Z (depth) sorting with alpha blending (ZSORT)</summary>
        ZSORT,
        /// <summary>Dual depth peeling (DDP) (261230Cl 訂正)</summary>
        DDP

    }
    #endregion Enum

    #region イベント
    public new MouseEventHandler MouseMove;
    public new MouseEventHandler MouseDown;
    public new MouseEventHandler MouseUp;

    public new PaintEventHandler Paint;


    /// <summary>WorldMatrixが変化したときに発生するイベント.</summary>
    [Browsable(true)]
    [Description("WorldMatrixが変化したときに発生するイベント. マウスで回転させた場合や、WorldMatrixに直接 set したときに発生。")]
    public event EventHandler WorldMatrixChanged;

    /// <summary>ProjWidthが変化したときに発生するイベント.</summary>
    [Browsable(true)]
    [Description("ProjWidthが変化したときに発生するイベント. マウス操作(右ドラッグ/ホイール)でズームした場合や、ProjWidthに直接 set したときに発生。")]
    public event EventHandler ProjWidthChanged; // 260703Cl 追加: WorldMatrixChanged と同型

    /// <summary>ProjectionModeが変化したときに発生するイベント. 261105Cl 追加</summary>
    [Browsable(true)]
    [Description("ProjectionModeが変化したときに発生するイベント. CTRL+右ダブルクリックで切り替えた場合や、ProjectionModeに別の値を set したときに発生。")]
    public event EventHandler ProjectionModeChanged; // 261105Cl 追加: 呼び出し側の投影モードの表示 (コンボなど) を CTRL+右ダブルクリックの切替に合わせるため

    #endregion イベント

    #region プロパティ

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    public string ToolTip { set { toolTip.SetToolTip(glControl, value); } }

    /// <summary>VisualStudioデザイナーの編集の時はTrue</summary>
    public new bool DesignMode
    {
        get
        {
            if (LicenseManager.UsageMode == LicenseUsageMode.Designtime)
                return true;
            System.Windows.Forms.Control ctrl = this;
            while (ctrl != null)
            {
                if (ctrl.Site != null && ctrl.Site.DesignMode)
                    return true;
                ctrl = ctrl.Parent;
            }
            return false;
        }
    }

    public int Program { get; } = -1;
    public int TextProgram { get; } = -1; // (260319Ch) ZSORT text path は専用 shader program に分離する
    public int PostProcessProgram { get; } = -1; // (260319Ch) PPLL/DDP の後段 AA は別 fragment shader で合成する
    public int CacheKey { get; } = 0; // (260319Ch) context 跨ぎの text texture cache 衝突を避ける

    #region PPLL関連
    // This is the maximum supported framebuffer width and height. We
    // could support higher resolutions, but this is reasonable for
    // this application

    /// <summary>画像の最大幅 (PPLL・DDPのパラメータ). 261209Cl: 変えると次の Render で PPLL・DDP の資源を作り直す. 261231Cl: 描く範囲のほうが大きければ Render が広げる</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    //public int MaxWidth { get; set; } = 2560; // 261209Cl 変更前
    public int MaxWidth { get; set { if (field != value) { field = value; sizedResourcesStale = true; } } } = 2560; // 261209Cl 変更

    /// <summary>画像の最大高さ (PPLL・DDPのパラメータ). 261209Cl: 変えると次の Render で PPLL・DDP の資源を作り直す. 261231Cl: 描く範囲のほうが大きければ Render が広げる</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    //public int MaxHeight { get; set; } = 1440; // 261209Cl 変更前
    public int MaxHeight { get; set { if (field != value) { field = value; sizedResourcesStale = true; } } } = 1440; // 261209Cl 変更

    /// <summary>
    /// PPLL時の最大ノード数を決める係数. NodeCoefficient * MaxWidth * MaxHeight * 24 bytes　(=5*float+ 1*uint)  分のメモリーが確保される
    /// (シェーダの 1 ノードは std430 の配列で 32 bytes を占めるので、入るノードの数は NodeCoefficient * MaxWidth * MaxHeight の 3/4。261230Cl 訂正)
    /// ここの数値をどれくらい大きくするか。オリジナルでは20にしていたが。。。
    /// この値を変更しても、SetShader()は実行されない (その後FragShaderを変更する必要あり)。 (261209Cl: 下の行に改めた)
    /// 261209Cl: 資源は最初の Render で作るので、オブジェクト初期化子で与えた値が効く。後から変えても次の Render で作り直す。
    /// ただし処理系の SSBO の上限 (GL_MAX_SHADER_STORAGE_BLOCK_SIZE) を超える分は確保しない (あふれた断片は描かれない)
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    //public int NodeCoefficient { get; set; } = 10; // 261209Cl 変更前
    public int NodeCoefficient { get; set { if (field != value) { field = value; sizedResourcesStale = true; } } } = 10; // 261209Cl 変更

    /// <summary>PPLL時に、どれだけの数の重なり合いを考慮するかをパラメータ.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    public int MaxFragments { get; set; } = 100;

    /// <summary>DDP 時に最大何回 peel pass を回すか. 1 pass で前後 2 層ずつ進む。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    public int DualDepthPeelingPasses { get; set; } = 12; // (260319Ch) 品質と速度の中間点として 24 層相当を既定値にする

    /// <summary>
    /// DDP peel loop の終了判定に occlusion query を使うか。
    /// 既定では GPU/CPU stall を避けるため無効。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    public bool DualDepthPeelingUseOcclusionQuery { get; set; } = false; // (260319Ch) 速度優先の既定値では query の同期待ちを避ける

    /// <summary>OIT 系パスの最終画像に対する後段 AA.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    public PostAntiAliasingModes PostAntiAliasing
    {
        get => field;
        set
        {
            field = value;
            if (!DesignMode && Program != -1)
                Render();
        }
    } = PostAntiAliasingModes.None; // 260717Cl 変更: C#14 field キーワードで backing field を除去 (以下同様)

    #endregion

    /// <summary>
    /// 透明度計算としてZsort(要410以上) あるいはPPLL (要430以上)を用いるか.
    /// コンストラクタのみで設定可能
    /// </summary>
    [Category("Rendering properties")]
    public FragShaders FragShader { get; } = FragShaders.ZSORT;

    #region Depth Cueing
    /// <summary>Depth cueingのプロパティ。変更すると、SetDepthCueing()が走る.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    public (bool Enabled, double Zfar, double Znear) DepthCueing
    {
        get => field;
        set
        {
            field = value;
            if (!DesignMode && Program != -1)
                setDepthCueing();
        }
    } = (false, -1.5, 0.5);

    #endregion

    public static bool DisableTextRendering { get; set; } = true;

    #region マウス関連
    /// <summary>マウスによる回転操作を許可するか</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Mouse Operation")]
    public bool AllowMouseRotation { get; set; } = true;

    /// <summary>マウスによる平行移動操作を許可するか</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Mouse Operation")]
    public bool AllowMouseTranslating { get; set; } = true;

    /// <summary>マウスによるスケーリング操作を許可するか</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Mouse Operation")]
    public bool AllowMouseScaling { get; set; } = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Mouse Operation")]
    public RotationModes RotationMode { get; set; } = RotationModes.Object;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Mouse Operation")]
    public TranslatingModes TranslatingMode { get; set; } = TranslatingModes.View;

    #endregion


    /// <summary>投影モード</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Rendering properties")]
    //public ProjectionModes ProjectionMode { get => projectionMode; set { projectionMode = value; setProjMatrix(); } } // 261105Cl 変更前
    public ProjectionModes ProjectionMode
    {
        get => projectionMode;
        set
        {
            var changed = projectionMode != value; // 261105Cl 追加
            projectionMode = value;
            setProjMatrix();
            if (changed) ProjectionModeChanged?.Invoke(this, EventArgs.Empty); // 261105Cl 追加: 値が変わったときだけ (同じ値の set では出さない)
        }
    }
    private ProjectionModes projectionMode = ProjectionModes.Orhographic;

    /// <summary>バックグラウンドカラー</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Rendering properties")]
    public Col4 BackgroundColor { get => field; set { field = value; Render(); } } = Col4.White;

    #region Geometry関連

    /// <summary>光源(Light)の位置</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Vec3d LightPosition { get => field; set { field = value; lightPositionF = value.ToV3f(); Render(); } } = new(10, 10, 10);

    private Vec3f lightPositionF = new(10, 10, 10);

    /// <summary>回転中心座標 (ワールド回転および光源に対して共通)</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Vec3d RotationCenter { get; set; } = new Vec3d(0, 0, 0);

    /// <summary>ワールド座標系マトリックス. setすると、Renderし、WorldMatrixChangedイベントが発生</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Mat4d WorldMatrix
    {
        get => worldMatrix;
        set
        {
            worldMatrix = value;
            worldMatrixF = WorldMatrix.ToM4f();
            Render();
            // WorldMatrixChanged?.Invoke(this, new EventArgs());
            WorldMatrixChanged?.Invoke(this, EventArgs.Empty); // (260320Ch) 不要な EventArgs 生成を避ける
        }
    }

    private Mat4d worldMatrix = Mat4d.Identity;
    private Mat4f worldMatrixF = Mat4f.Identity;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Browsable(false)]
    [Category("Geometry")]
    public Matrix3D WorldMatrixEx
    {
        get => worldMatrix.ToMatrix3D();
        set
        {
            if (value != null)
            {
                worldMatrix.M11 = value.E11; worldMatrix.M12 = value.E12; worldMatrix.M13 = value.E13;
                worldMatrix.M21 = value.E21; worldMatrix.M22 = value.E22; worldMatrix.M23 = value.E23;
                worldMatrix.M31 = value.E31; worldMatrix.M32 = value.E32; worldMatrix.M33 = value.E33;
                worldMatrixF = worldMatrix.ToM4f();
                Render();
            }
        }
    }
    public static List<(string Product, string Version)> GraphicsInfo { get; set; } = [];

    /// <summary>カメラの位置</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Vec3d ViewFrom { get => viewFrom; set { viewFrom = value; viewFromF = value.ToV3f(); setViewMatrix(); } }

    private Vec3d viewFrom = new(0, 0, 20);
    private Vec3f viewFromF = new(0, 0, 20);

    /// <summary>カメラのターゲット</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Vec3d ViewTo { get => field; set { field = value; setViewMatrix(); } } = new(0, 0, 0);

    /// <summary>カメラの上方向</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Vec3d ViewUp { get => field; set { field = value; setViewMatrix(); } } = new(0, 1, 0);

    /// <summary>カメラ(ビュー)マトリックス</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Mat4d ViewMatrix { get => field; set { field = value; viewMatrixF = value.ToM4f(); Render(); } } = Mat4d.Identity;

    private Mat4f viewMatrixF = Mat4f.Identity;

    private void setViewMatrix() => ViewMatrix = Mat4d.LookAt(ViewFrom, ViewTo, ViewUp);

    /// <summary>投影面における中心位置(2次元)</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Vec2d ProjCenter { get => projCenter; set { projCenter = value; setProjMatrix(); } }

    private Vec2d projCenter = new(0, 0);

    /// <summary>投影面の横の長さ(GL空間での単位)</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] //260405Cl 追加
    [Category("Geometry")]
    // (261106Ch) 変更前: 投影行列の更新後にイベントを発生させる順序は維持。
    /*
    public double ProjWidth { get => projWidth; set { projWidth = value; setProjMatrix(); ProjWidthChanged?.Invoke(this, EventArgs.Empty); } } // 260703Cl ズーム操作(右ドラッグ/ホイール)・直接set のどちらでもイベント発生

    private double projWidth = 4f;
    */
    public double ProjWidth { get; set { field = value; setProjMatrix(); ProjWidthChanged?.Invoke(this, EventArgs.Empty); } } = 4f; // (261106Ch)

    // 260529Cl 追加: GL 描画対象(実 back buffer)のピクセルサイズを取得する。
    // Windows on ARM (x64 エミュレーション) 環境では WinForms の ClientSize と
    // GLFW 子ウィンドウの実バックバッファサイズがズレるケースがあり、
    // ClientSize 基準で Viewport / 投影行列を組むと描画がはみ出したり、
    // リサイズ後にアスペクト比が崩れたりする。GL 系の長さは全てここに統一する。
    // (マウス座標は WinForms イベント座標系なので ClientSize のまま使う。)
    private (int Width, int Height) getRenderTargetPixels()
    {
        if (glControl is null)
            return (0, 0);
        var fb = glControl.FramebufferPixelSize;
        var result = (fb.Width > 0 && fb.Height > 0)
            ? (fb.Width, fb.Height)
            : (glControl.ClientSize.Width, glControl.ClientSize.Height);
        // 260529Cl 追加: 診断ログ。同一値が連続する場合はスキップして、サイズ変化のみ記録する
        if (_glLog && result != _lastLoggedRT)
        {
            // 260529Cl 修正: glControl.Name は "glControl{N}" (内部連番) なので、外側 UserControl 自身の Name (= FormRotation で振った "glControlReciProObjects" 等) を使う
            OpenTK.GLControl.GLDebugLog.Log(this.Name, "getRenderTargetPixels",
                $"[inner={glControl.Name}] => ({result.Item1},{result.Item2}) fb=({fb.Width},{fb.Height}) cs=({glControl.ClientSize.Width},{glControl.ClientSize.Height})");
            _lastLoggedRT = result;
        }
        return result;
    }
    private (int, int) _lastLoggedRT = (-1, -1); // 260529Cl 追加: 直近ログした値 (delta logging 用)
    private int _renderLogCount = 0; // 260529Cl 追加: Render 入口の初期数回のログ用カウンタ
    private int _renderLogCount2 = 0; // 260529Cl 追加: Render が早期 return を通過した後の初期数回のログ用カウンタ
    private int _viewportLogCount = 0; // 260529Cl 追加: GL.Viewport 設定直後の readback ログ用カウンタ

    // 260529Cl: 診断モード (環境変数 RECIPRO_GLDIAG)。未設定=通常 (ログ無し)。詳細: .project-guidance/ReciPro/ReciPro_WindowsOnARM_OpenGL.md
    //   RECIPRO_GLDIAG=1     → 実描画のまま診断ログを出力 (GL_RENDERER / Viewport readback 等)
    //   RECIPRO_GLDIAG=bands → 上記ログ + 通常描画を BLUE/MAGENTA/RED カラーバンドに置換 (swapchain 実サイズの可視化)
    private static readonly bool _glLog = OpenTK.GLControl.GLDebugLog.Enabled; // ログ全般のゲート (文字列生成も抑止する用)
    private static readonly bool _glDiagBands =
        string.Equals(Environment.GetEnvironmentVariable("RECIPRO_GLDIAG"), "bands", StringComparison.OrdinalIgnoreCase);
    private static bool _glRendererLogged = false; // GL_VENDOR/RENDERER/VERSION は 1 回だけログする

    // 260529Cl 追加: Windows on ARM (GLOn12 = Mesa d3d12 gallium) の swapchain stuck 対策 (FormMain glControlAxes 等の
    // 固定サイズ GLControl で下半分が黒くなる症状)。小サイズの空描画で DXGI swapchain が生成されると、その後の高さ方向
    // ResizeBuffers が効かずサイズが固定化する。空描画 (描画対象が無い) の間は FB0 を触らず、swapchain の最初の生成を
    // 最初の実コンテンツ描画 (= 最終サイズ) まで遅延させることで、正しいサイズで生成させる。実コンテンツ描画後は
    // swapchain が確保済みなので通常どおり空描画もクリアする。ARM 以外は従来挙動 (影響なし)。
    // 詳細: .project-guidance/ReciPro/ReciPro_WindowsOnARM_OpenGL.md
    private static readonly bool _isArm64 =
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
    private bool _hasRenderedContent = false; // 実コンテンツを1回でも描画したか (ARM の swapchain 遅延生成解除用)

    // 260529Cl 追加 (診断用): GL コンテキストの素性 (vendor/renderer/version/GLSL) を 1 回だけログする。
    // ARM x64 エミュ環境では ICD が GLOn12 (OpenGL→D3D12 マッピング層) の可能性が高く、その場合 default framebuffer の
    // swapchain がリサイズに追従しない既知問題が疑われるため、まず renderer の素性を確定する。
    private void logGlRendererOnce()
    {
        if (!_glLog || _glRendererLogged) return;
        _glRendererLogged = true;
        try
        {
            OpenTK.GLControl.GLDebugLog.Log("RENDER_PROBE", "GL_RENDERER",
                $"VENDOR={GL.GetString(StringName.Vendor)} | RENDERER={GL.GetString(StringName.Renderer)} | " +
                $"VERSION={GL.GetString(StringName.Version)} | GLSL={GL.GetString(StringName.ShadingLanguageVersion)}");
        }
        catch { /* 診断ログ失敗で本体を巻き込まない */ }
    }

    // 260529Cl 追加 (診断用): 通常描画の代わりに既知色のバンドを default framebuffer に塗って提示する。
    // GL の Y 軸は下が原点 (Y-up) なので、正常環境では画面上→下が BLUE / MAGENTA / RED に見えるはず。
    // ・色の並びが上下逆 → ARM ドライバが Y-down で提示している。
    // ・下端 (RED) が黒のまま → drawable/swapchain が初期の小サイズに stuck し、下部が addressable でない (仮説D)。
    // ・全体が上 1/3 程度に圧縮されて下が黒 → swapchain が初期 94px 高に固定。
    // viewport の readback と cached/live framebuffer サイズも併せてログする。
    private void renderArmDiagnostic()
    {
        var (fbW, fbH) = getRenderTargetPixels();
        if (fbW <= 0 || fbH <= 0) return;
        var live = glControl.FramebufferPixelSizeLive;
        var cached = glControl.FramebufferPixelSize;

        GL.Disable(EnableCap.ScissorTest);
        GL.Viewport(0, 0, fbW, fbH);
        GL.ClearColor(1f, 0f, 1f, 1f); // 全面マゼンタ (clear が full buffer に届くかの基準色)
        GL.Clear(ClearBufferMask.ColorBufferBit);

        GL.Enable(EnableCap.ScissorTest);
        GL.Scissor(0, 0, fbW, fbH / 3);               // GL Y-up: 画面下 1/3
        GL.ClearColor(1f, 0f, 0f, 1f); GL.Clear(ClearBufferMask.ColorBufferBit); // RED
        GL.Scissor(0, fbH - fbH / 3, fbW, fbH / 3);   // GL Y-up: 画面上 1/3
        GL.ClearColor(0f, 0f, 1f, 1f); GL.Clear(ClearBufferMask.ColorBufferBit); // BLUE
        GL.Disable(EnableCap.ScissorTest);
        GL.ClearColor(BackgroundColor); // 260529Cl: 診断で変更した ClearColor を元へ戻す (この関数を GL 状態的に自己完結させる)

        GL.GetInteger(GetPName.Viewport, _diagVp);
        OpenTK.GLControl.GLDebugLog.Log(this.Name, "GLDIAG/bands",
            $"rt=({fbW},{fbH}) cachedFB=({cached.Width},{cached.Height}) liveFB=({live.Width},{live.Height}) " +
            $"GL_VIEWPORT=({_diagVp[0]},{_diagVp[1]},{_diagVp[2]},{_diagVp[3]})");

        if (!renderingForBitmapCapture)
            glControl.SwapBuffers();
    }
    private readonly int[] _diagVp = new int[4]; // 260529Cl 追加 (診断用): GL_VIEWPORT readback バッファ

    /// <summary>プロジェクション(投影)マトリックス</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Category("Geometry")]
    public Mat4d ProjMatrix { get => field; set { field = value; projMatrixF = value.ToM4f(); Render(); } } = Mat4d.Identity;

    private Mat4f projMatrixF = Mat4f.Identity;
    private void setProjMatrix()
    {
        // 260529Cl 変更: ClientSize ではなく実 back buffer 基準でゼロ判定 (ARM の DPI 仮想化対策)
        var (rtW, rtH) = getRenderTargetPixels();
        if (glControl is null || rtW <= 0 || rtH <= 0)
            return; // (260320Ch) 初期化途中や最小化直後のゼロサイズでは投影行列を更新しない

        // 260529Cl 変更: アスペクト比は取得済の (rtW, rtH) で直接計算する
        double x = projCenter.X, y = projCenter.Y, w = ProjWidth / 2, h = ProjWidth * rtH / rtW / 2;
        double left = x - w, right = x + w, bottom = y - h, top = y + h;
        double zNear = 1f, coeff = zNear / viewFrom.Length;
        if (projectionMode == ProjectionModes.Orhographic)
            ProjMatrix = Mat4d.CreateOrthographicOffCenter(left, right, bottom, top, -1000, 1000);
        else
            ProjMatrix = Mat4d.CreatePerspectiveOffCenter(left * coeff, right * coeff, bottom * coeff, top * coeff, zNear, 1000);
    }
    #endregion


    #endregion プロパティ

    #region ロード関連
    /// <summary>//バージョンチェック。メモリの例外（通常のCatchでは捉えられない）を吐くので別メソッドにした。</summary>
    private static string[] CheckVersion()
    {
        try
        {
            var versionString = GL.GetString(StringName.Version);
            // 261231Cl 変更前: 後ろのドライバーの番号 ("4.6 (Core Profile) Mesa 23.1.0" の 23) まで拾っていた
            //var ver = versionString?
            //    .Split(['.', ' '], StringSplitOptions.RemoveEmptyEntries)
            //    .Where(s => s.All(char.IsDigit))
            //    .Take(3)
            //    .ToArray();
            var ver = versionString? // 261231Cl 変更: 数字で始まる最初の語だけを見る
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(s => char.IsDigit(s[0]))?
                .Split('.')
                .Where(s => s.Length > 0 && s.All(char.IsDigit))
                .Take(3)
                .ToArray();

            return ver switch
            {
                null or { Length: 0 } => null,
                { Length: 1 } => [ver[0], "0", "0"],
                //{ Length: 2 } => [ver[0], ver[1], "0"], // 261231Cl 変更前
                { Length: 2 } or [_, _, { Length: > 1 }] => [ver[0], ver[1], "0"], // 261231Cl 変更: 3 番目が 2 桁以上のとき ("4.6.14830" など) はドライバーの番号
                _ => ver,
            }; // (260320Ch) 長さごとの補完を switch 式で簡潔にまとめる
        }
        catch { return null; } // (260320Ch) probe 失敗は呼び出し元のフォールバックに委ねる
    }

    private static GLControlSettings createGlControlSettings(FragShaders shaderMode, bool forVersionProbe = false)
    {
        var apiVersion = shaderMode == FragShaders.PPLL ? VersionForPpllApi :
            shaderMode == FragShaders.DDP ? VersionForDdpApi : VersionForZsortApi; // (260319Ch) DDP は OpenGL 4.1 core context で作成する
        // 260529Cl 変更: Windows on ARM (x64 エミュ) では ZSORT モードの MSAA (NumberOfSamples=2) バックバッファが
        // 初回 WM_SIZE 後にドライバ側で正しく再確保されない症状 (固定サイズ GLControl で描画が壊れる) が確認されたため、
        // ARM64 ホスト OS では MSAA を無効化する。stretching コントロールが複数回リサイズで自己修復するのに対し、
        // 固定サイズコントロールは初回 resize のままバッファが残るためアスペクト比ズレ・黒帯・はみ出しが顕在化する。
        int samples = shaderMode == FragShaders.ZSORT ? 2 : 0;
        if (samples > 0 && _isArm64) // 260529Cl: ARM では MSAA を無効化 (back buffer 再確保不具合回避)
            samples = 0;
        return new GLControlSettings()
        {
            APIVersion = apiVersion,
            NumberOfSamples = forVersionProbe ? 0 : samples,
            StencilBits = 8,
            DepthBits = 16,
            Profile = OpenTK.Windowing.Common.ContextProfile.Core,
        };
    }

    // private static int checkSupportedVersion(params FragShaders[] shaderModes) // (261106Ch) 旧シグネチャ
    private static int checkSupportedVersion(params ReadOnlySpan<FragShaders> shaderModes) // (261106Ch) 候補は同期的に列挙するだけ。
    {
        foreach (var shaderMode in shaderModes)
        {
            try
            {
                using var glcontrol = new GLControl(createGlControlSettings(shaderMode, true));
                glcontrol.MakeCurrent();
                var ver = CheckVersion();
                if (ver == null)
                    continue;

                int version = 0;
                if (int.TryParse(ver[0], out var temp0))
                    version += temp0 * 100;
                if (int.TryParse(ver[1], out var temp1))
                    version += temp1 * 10;
                if (int.TryParse(ver[2], out var temp2))
                    version += temp2;
                if (version > 0)
                    return version;
            }
            catch
            {
                // (260319Ch) 要求バージョンを満たさない context 生成はここで安全に握りつぶし、次候補へフォールバックする。
            }
        }
        return 0;
    }

    /// <summary>GLControlのGraphicsを得る。メモリの例外（通常のCatchでは捉えられない）を吐くので別メソッドにした。</summary>
    private static Graphics getGraphics(GLControl control)
    {
        try { return control.CreateGraphics(); }
        catch { return null; }
    }

    /// <summary>静的コンストラクタ. バージョン情報などはここでチェック</summary>
    static GLControlAlpha()
    {
        // 260612Cl 追加: GL 無し環境 (CI の GUI smoke 等) 用の明示スキップ。checkSupportedVersion は
        // GL コンテキストを実生成して判定するが、GPU 無しの hosted runner (GDI Generic 1.1) では
        // 例外が WndProc 内で発生して ThreadExceptionDialog ("Microsoft .NET") がモーダル表示され、
        // 静的初期化ごと永久ブロックする (ReciPro attach-arm64-experimental.yml run 27384362544 で実証)。
        // 環境変数で WMI/GL 判定を丸ごとスキップし、既存の OpenGL 無効フォールバック (issues #48 #55 と
        // 同じ DisablingOpenGL=true 経路) へ直行する。通常環境では完全 no-op
        //if (Environment.GetEnvironmentVariable("CRYSTALLOGRAPHY_DISABLE_OPENGL") == "1") // 261209Cl 変更前
        if (Environment.GetEnvironmentVariable("CRYSTALLOGRAPHY_DISABLE_OPENGL") == "1"
            || (AppContext.TryGetSwitch(DisableOpenGLSwitch, out var disabledByHost) && disabledByHost)) // 261209Cl 変更: ホストの設定 (ReciPro のメニュー「全ての OpenGL を無効化」など) でも判定ごと飛ばす
        {
            DisablingOpenGL = true;
            return;
        }

        // 260420Cl WMI/OpenGL 初期化を try/catch で囲む。
        //   issues #48 #55 で Windows 10 環境において WMI リポジトリ破損等で
        //   ManagementException("Classe non valide") が発生し、静的コンストラクタが
        //   TypeInitializationException を投げてアプリ全体が起動不能になる事例が報告されている。
        //   ここで例外を握り潰し、OpenGL 無効化フォールバック(DisablingOpenGL=true)へ倒す。

        //ビデオカード検索
        try // 260420Cl 追加 WMI クエリを try/catch で保護
        {
            using var searcher = new ManagementObjectSearcher(new SelectQuery("Win32_VideoController")); // (260320Ch) WMI リソースを確実に解放する
            using var videoControllers = searcher.Get();
            foreach (ManagementObject envVar in videoControllers)
                GraphicsInfo.Add((Convert.ToString(envVar["name"]) ?? string.Empty, Convert.ToString(envVar["DriverVersion"]) ?? string.Empty)); // (260320Ch) null 安全に GPU 情報を記録する
        }
        catch (Exception e) // 260420Cl 追加 WMI リポジトリ破損や Win32_VideoController 未提供環境で落ちないようにする
        {
            Debug.WriteLine($"GLControlAlpha: WMI Win32_VideoController query failed: {e.Message}");
        }


        try // 260420Cl 追加 OpenGL コンテキスト生成/シェーダ検査中の例外もフォールバック処理へ倒す
        {
            Version = checkSupportedVersion(FragShaders.PPLL, FragShaders.ZSORT); // (260319Ch) まず 4.3、次に 4.1 を試して実際に使える上限を判定
        }
        catch (Exception e) // 260420Cl 追加 ドライバ不良でもアプリ自体は起動を継続させる
        {
            Debug.WriteLine($"GLControlAlpha: OpenGL version check failed: {e.Message}");
            Version = 0;
        }

        if (Version == 0)
        {
            DisablingOpenGL = true;
            return;
        }
    }

    // 260621Cl 追加 (§2.5): コンテキストメニュー項目を実行時にコード側多言語化する。GLControlAlpha は OpenGL
    // プロジェクト所属で Crystallography.Controls.CodeLocalizer を参照できないため、Localization.Loc を直接使う個別実装。
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (DesignMode) return;
        try
        {
            toolStripMenuItemProjectionMode.Text = Loc(en: "Projection mode", ja: "投影モード", de: "Projektionsmodus", fr: "Mode de projection", es: "Modo de proyección", pt: "Modo de projeção", it: "Modalità di proiezione", ru: "Режим проекции", zhHans: "投影模式", zhHant: "投影模式", ko: "투영 모드");
            toolStripMenuItemRenderTransparency.Text = Loc(en: "Rendering transparency", ja: "描画の透明度", de: "Rendering-Transparenz", fr: "Transparence du rendu", es: "Transparencia de renderizado", pt: "Transparência da renderização", it: "Trasparenza di rendering", ru: "Прозрачность рендеринга", zhHans: "渲染透明度", zhHant: "繪製透明度", ko: "렌더링 투명도");
            toolStripMenuItemRotate.Text = Loc(en: "Left drag: Rotate", ja: "左ドラッグ: 回転", de: "Ziehen mit links: Drehen", fr: "Glisser gauche : rotation", es: "Arrastrar con izquierdo: Rotar", pt: "Arrastar com o esquerdo: girar", it: "Trascinamento sinistro: ruota", ru: "Перетаскивание ЛКМ: вращение", zhHans: "左键拖动：旋转", zhHant: "左鍵拖曳: 旋轉", ko: "왼쪽 드래그: 회전");
            toolStripMenuItemTranslate.Text = Loc(en: "Middle drag: Translate", ja: "中ドラッグ: 平行移動", de: "Ziehen mit Mitte: Verschieben", fr: "Glisser milieu : translation", es: "Arrastrar con central: Trasladar", pt: "Arrastar com o meio: transladar", it: "Trascinamento centrale: trasla", ru: "Перетаскивание СКМ: перемещение", zhHans: "中键拖动：平移", zhHant: "中鍵拖曳: 平移", ko: "가운데 드래그: 이동");
            toolStripMenuItemChange.Text = Loc(en: "Right drag: Change", ja: "右ドラッグ: 変更", de: "Rechts ziehen: Ändern", fr: "Glisser droit : modifier", es: "Arrastre derecho: cambiar", pt: "Arrastar direita: Alterar", it: "Trascina destro: Modifica", ru: "Перетаскивание ПКМ: изменить", zhHans: "右键拖动: 更改", zhHant: "右鍵拖曳：變更", ko: "오른쪽 드래그: 변경");
            toolStripMenuItem4.Text = Loc(en: "Background color (RGB)", ja: "背景色 (RGB)", de: "Hintergrundfarbe (RGB)", fr: "Couleur de fond (RVB)", es: "Color de fondo (RGB)", pt: "Cor de fundo (RGB)", it: "Colore di sfondo (RGB)", ru: "Цвет фона (RGB)", zhHans: "背景色 (RGB)", zhHant: "背景色 (RGB)", ko: "배경색 (RGB)");
            inputRGAndB0255ToolStripMenuItem.Text = Loc(en: "Input values of R, G, B (0-255)", ja: "R, G, B の値を入力 (0-255)", de: "Werte für R, G, B eingeben (0-255)", fr: "Saisir les valeurs de R, G, B (0-255)", es: "Introduzca los valores de R, G, B (0-255)", pt: "Insira os valores de R, G, B (0-255)", it: "Inserisci i valori di R, G, B (0-255)", ru: "Введите значения R, G, B (0-255)", zhHans: "输入 R, G, B 值 (0-255)", zhHant: "輸入 R, G, B 值 (0-255)", ko: "R, G, B 값 입력 (0-255)");
            showHintsToolStripMenuItem.Text = Loc(en: "Show hints", ja: "ヒントを表示", de: "Hinweise anzeigen", fr: "Afficher les astuces", es: "Mostrar sugerencias", pt: "Mostrar dicas", it: "Mostra suggerimenti", ru: "Показывать подсказки", zhHans: "显示提示", zhHant: "顯示提示", ko: "힌트 표시");
        }
        catch { /* 多言語化失敗で Load を止めない */ }
    }

    /// <summary>コンストラクタ. Zsort, DDP, PPLLは、コンストラクタで決める. 生成後に変更はできない。</summary>
    public GLControlAlpha(FragShaders shaders = FragShaders.ZSORT)
    {
        InitializeComponent();
        renderAction = Render; // (260319Ch) Invoke 用 delegate を使い回して描画要求時の小さな確保を避ける
        CacheKey = System.Threading.Interlocked.Increment(ref CacheKeySeed); // (260319Ch) control ごとに一意の cache key を振る

        // 260731Cl 追加: ダークモード時は既定の背景色をフォーム背景に合わせる。Application.SetColorMode(Dark) 有効時、
        // System.Drawing.SystemColors はダーク値へ再マップされる (Control = #202020)。ライトモードでは従来どおり White。
        if (Application.IsDarkModeEnabled)
            BackgroundColor = SystemColors.Control;

        if (DisablingOpenGL || DesignMode || !ZsortEnabled)
            return;

        if (shaders == FragShaders.PPLL && !PpllEnabled)
            shaders = FragShaders.ZSORT; // (260319Ch) 4.3 未満では安全側で ZSORT にフォールバックする
        if (shaders == FragShaders.DDP && !DdpEnabled)
            shaders = FragShaders.ZSORT; // (260319Ch) DDP も 4.1 未満なら通常描画へ戻す

        FragShader = shaders;

        crashGuardMark("create the window and the GL context"); // 261209Cl 追加 (ReciPro issue #75): PPLL・DDP の準備の段を印に書く (済んだらコンストラクタの末尾で消す)

        #region glControlの初期化
        SuspendLayout();
        // glControlのコンストラクタで、GraphicsModeを指定する必要があるが、これをするとデザイナが壊れるので、ここに書く。
        var setting = createGlControlSettings(FragShader); // (260319Ch) shader 要件に応じて 4.1 / 4.3 core context を明示要求する

        glControl = new GLControl(setting)
        {
            //BackColor = Color.White,
            BackColor = Application.IsDarkModeEnabled ? SystemColors.Control : Color.White, // 260731Cl 変更: ダークモード追随 (初回描画前の WinForms 背景も一致させる)
            Name = $"glControl{N}",
            Text = $"glControl{N++}",
            Dock = DockStyle.Fill,
        };
      
        glControl.Paint += glControl_Paint;
        glControl.MouseDown += glControl_MouseDown;
        glControl.MouseMove += glControl_MouseMove;
        glControl.MouseWheel += GlControl_MouseWheel;
        glControl.MouseUp += glControl_MouseUp;
        glControl.Resize += glControl_Resize;

        Controls.Add(glControl);
        ResumeLayout();

        var g = getGraphics(glControl);
        if (g == null)
            return;
        glControlGraphics = g;
        
        #endregion

        //Shader転送
        crashGuardMark("compile and link the shaders"); // 261209Cl 追加
        // 261230Cl 変更前
        //var frag = FragShader == FragShaders.ZSORT ?
        //    Properties.Resources.fragZSORT :
        //    FragShader == FragShaders.DDP ?
        //    Properties.Resources.fragDDP : // (260319Ch) DDP は fragDDP.c を使う
        //    Properties.Resources.fragPPLL.Replace("MAX_FRAGMENTS ##", $"MAX_FRAGMENTS {MaxFragments}");
        var frag = FragShader switch // 261230Cl 変更
        {
            FragShaders.ZSORT => Properties.Resources.fragZSORT,
            FragShaders.DDP => Properties.Resources.fragDDP, // (260319Ch) DDP は fragDDP.c を使う
            _ => Properties.Resources.fragPPLL.Replace("MAX_FRAGMENTS ##", $"MAX_FRAGMENTS {MaxFragments}"),
        };

        Program = CreateShader(Properties.Resources.vert, Properties.Resources.geom, frag);
        var textFrag = FragShader == FragShaders.PPLL ? Properties.Resources.fragPPLLText : Properties.Resources.fragZSORTText;
        TextProgram = CreateShader(Properties.Resources.vertText, Properties.Resources.geom, textFrag); // (260319Ch) PPLL text は alpha-only shader に分けて黒四角を避ける
        if (FragShader != FragShaders.ZSORT)
            PostProcessProgram = CreateShader(Properties.Resources.vert, Properties.Resources.geom, Properties.Resources.fragFXAA); // (260319Ch) PPLL/DDP は最後に FXAA を掛けられるようにする

        registerProgramLocations(Program); // (260319Ch) mesh program 用の共通 uniform location を登録
        if (TextProgram > 0)
            registerProgramLocations(TextProgram); // (260319Ch) text program にも同じ view/proj/depth-cueing を配る
        if (PostProcessProgram > 0)
            registerProgramLocations(PostProcessProgram); // (260319Ch) post FXAA も ViewportSize / SceneTexture を共有登録する

        GL.UseProgram(Program);

        GL.Disable(EnableCap.CullFace);//CullFaceは常に無効

        crashGuardMark("prepare the post-process texture and the subroutines"); // 261209Cl 追加
        if (FragShader == FragShaders.PPLL)
        {
            //initShaderStorage(); //Shader storage初期化 // 261209Cl 変更前: ここではオブジェクト初期化子の値 (NodeCoefficient など) がまだ入っておらず、常に既定の大きさで確保していた
            // 261209Cl 変更: Shader storage は最初の Render で作る (sizedResourcesStale)
            initPostProcessTexture(); // (260319Ch) PPLL の最終カラーを FXAA 用 texture にコピーできるようにする

            GL.Disable(EnableCap.DepthTest);//PPLLモードの時、 DepthTest無効、

            passPpll1Index = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passPPLL1"); // (260319Ch) UniformSubroutines には subroutine index を渡す
            passPpll2Index = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passPPLL2"); // (260319Ch) resource index ではなく API 対応の index を使う
            passNormalIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passNormal"); // 261231Cl 復活
            passPpllTextIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passLabelOverlay"); // (260319Ch) text pixel ごとに linked-list を再合成する PPLL 専用 path

            quad = new Quads(new Vec3d(-1, -1, 1), new Vec3d(1, -1, 1), new Vec3d(1, 1, 1), new Vec3d(-1, 1, 1), new Material(0), DrawingMode.Surfaces);
            ensureQuadBuffers(Program); // (260319Ch) fullscreen quad も control ごとの context key で生成する
        }
        else if (FragShader == FragShaders.DDP)
        {
            //initDualDepthPeeling(); // (260319Ch) DDP 用 ping-pong FBO と accumulation texture を初期化する // 261209Cl 変更前
            // 261209Cl 変更: DDP の FBO・texture も最初の Render で作る (MaxWidth・MaxHeight をオブジェクト初期化子で与えられるように)
            initPostProcessTexture(); // (260319Ch) DDP でも final composite を FXAA へ渡せるようにする

            GL.Disable(EnableCap.DepthTest); // (260319Ch) DDP の peel pass 自体は depth test を使わず custom min/max depth で進める
            GL.DepthMask(false);

            passDdpInitIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passDdpInit");
            passDdpPeelIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passDdpPeel");
            passDdpCompositeIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passDdpComposite");

            quad = new Quads(new Vec3d(-1, -1, 1), new Vec3d(1, -1, 1), new Vec3d(1, 1, 1), new Vec3d(-1, 1, 1), new Material(0), DrawingMode.Surfaces);
            ensureQuadBuffers(Program); // (260319Ch) DDP final composite でも fullscreen quad を使う
        }
        else
        {//Zsortモードの時、DepthTest有効
            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(true);

            GL.Hint(HintTarget.LineSmoothHint, HintMode.Nicest);
            GL.Hint(HintTarget.PolygonSmoothHint, HintMode.Nicest);
            GL.Hint(HintTarget.PointSmoothHint, HintMode.Nicest);

            GL.Enable(EnableCap.LineSmooth);
            GL.Enable(EnableCap.PolygonSmooth);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        }

        crashGuardMark("draw an empty frame"); // 261209Cl 追加: 下の set... が Render を呼び、物の無い画面を消して入れ替える
        //Clip?.Generate(Program); // 261216Cl 変更前
        Clip?.Generate(Program, contextKey: CacheKey); // 261216Cl 変更: SetClip と同じく context key を渡す (G01。コンストラクタの中なので Clip はふつう null)
        if (TextProgram > 0)
            Clip?.Generate(TextProgram, false); // (260319Ch) text 側は clip plane の uniform だけ共有し、断面 polygon は mesh 側で維持する
        setDepthCueing();

        setViewMatrix();
        setProjMatrix();
        setDepthCueing();

        this.Disposed += GLControlAlpha_Disposed;
        crashGuardMark(null); // 261209Cl 追加: 部品の準備は済んだ (最初の 1 枚は Render でもう一度印を付けて描く)
    }

    private void GLControlAlpha_Disposed(object sender, EventArgs e)
    {
        Clip = null;
        glControl = null;
        glObjects.Clear();
        glControlGraphics.Dispose();
    }

    #region　Shaderの作成 (CreateShader)
    /// <summary>シェーダーを作成する。コンストラクタから呼ばれる (261230Cl 訂正)</summary>
    private int CreateShader(string vertexShaderCode, string geometryShaderCode, string fragmentShaderCode)
    {
        glControl.MakeCurrent();

        //なんかよくわからないが、GL.CreateProgram()を複数回呼び出すことで強制的に program の数値を進める. これをすると複数のGlControlを立ち上げてもバグらない。
        for (int i = 0; i < N; i++) GL.CreateProgram();
        
        int program = GL.CreateProgram();

        static int CompileShader(ShaderType type, string source)
        {
            int shader = GL.CreateShader(type);
            GL.ShaderSource(shader, source);
            GL.CompileShader(shader);
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int status);
            if (status == 0)
                throw new Exception($"Failed to compile {type}: {GL.GetShaderInfoLog(shader)}");
            return shader;
        }

        int vshader = CompileShader(ShaderType.VertexShader, vertexShaderCode);
        int fshader = CompileShader(ShaderType.FragmentShader, fragmentShaderCode);

        GL.AttachShader(program, vshader);
        GL.AttachShader(program, fshader);

        GL.LinkProgram(program);

        GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int success);
        if (success == 0)
        {
            string log = GL.GetProgramInfoLog(program);
            throw new Exception($"Could not link program: {log}");
        }

        GL.DetachShader(program, vshader);
        GL.DetachShader(program, fshader);

        GL.DeleteShader(vshader);
        GL.DeleteShader(fshader);
       
        return program;
    }

    private void registerProgramLocations(int program)
    {
        GL.UseProgram(program);
        programLocations[program] = new ProgramLocations
        {
            ViewportSize = GL.GetUniformLocation(program, "ViewportSize"),
            EyePosition = GL.GetUniformLocation(program, "EyePosition"),
            LightPosition = GL.GetUniformLocation(program, "LightPosition"),
            ViewMatrix = GL.GetUniformLocation(program, "ViewMatrix"),
            ProjMatrix = GL.GetUniformLocation(program, "ProjMatrix"),
            WorldMatrix = GL.GetUniformLocation(program, "WorldMatrix"),
            BackgroundColor = GL.GetUniformLocation(program, "BgColor"), // (260319Ch) PPLL と text depth cueing の両方で使い回す
            DepthCueingEnabled = GL.GetUniformLocation(program, "DepthCueing"),
            DepthCueingFar = GL.GetUniformLocation(program, "Far"),
            DepthCueingNear = GL.GetUniformLocation(program, "Near"),
            DepthTexture = GL.GetUniformLocation(program, "DepthTexture"),
            UseAnchorVisibility = GL.GetUniformLocation(program, "UseAnchorVisibility"),
            DepthBlenderTexture = GL.GetUniformLocation(program, "DepthBlenderTex"),
            FrontBlenderTexture = GL.GetUniformLocation(program, "FrontBlenderTex"),
            BackBlenderTexture = GL.GetUniformLocation(program, "BackBlenderTex"),
            SceneTexture = GL.GetUniformLocation(program, "SceneTexture")
        };
    }

    private void applyFrameUniforms(int program)
    {
        if (program < 1 || !programLocations.TryGetValue(program, out var locations))
            return;

        GL.UseProgram(program);
        // 260529Cl 変更: ViewportSize uniform は実 back buffer 基準 (ClientSize とのズレでアスペクトが崩れるのを防ぐ)
        var (vpW, vpH) = getRenderTargetPixels();
        GL.Uniform2(locations.ViewportSize, new Vector2(vpW, vpH));
        GL.Uniform3(locations.EyePosition, viewFromF);
        GL.Uniform3(locations.LightPosition, lightPositionF);
        GL.UniformMatrix4(locations.ViewMatrix, false, ref viewMatrixF);
        GL.UniformMatrix4(locations.ProjMatrix, false, ref projMatrixF);
        GL.UniformMatrix4(locations.WorldMatrix, false, ref worldMatrixF);

        var bgcolor = BackgroundColor.ToV3f();
        if (locations.BackgroundColor != -1)
            GL.Uniform3(locations.BackgroundColor, ref bgcolor);
    }

    private void applyDepthCueing(int program)
    {
        if (program < 1 || !programLocations.TryGetValue(program, out var locations))
            return;

        GL.UseProgram(program);
        GL.Uniform1(locations.DepthCueingEnabled, DepthCueing.Enabled ? 1 : 0);
        GL.Uniform1(locations.DepthCueingNear, (float)DepthCueing.Znear);
        GL.Uniform1(locations.DepthCueingFar, (float)DepthCueing.Zfar);
    }

    // 261230Cl 無効化: 下の 2 つ (copyPpllTextDepthTexture・bindPpllTextDepthTexture) はどこからも呼ばれていない
    //private void copyPpllTextDepthTexture()
    //{
    //    if (textDepthTex == 0 || glControl == null)
    //        return;
    //
    //    // 260529Cl 変更: ClientSize → 実 back buffer 基準 (ARM 環境のサイズミスマッチ対策)
    //    var (rtW, rtH) = getRenderTargetPixels();
    //    var width = Math.Min(rtW, MaxWidth);
    //    var height = Math.Min(rtH, MaxHeight);
    //    if (width <= 0 || height <= 0)
    //        return;
    //
    //    GL.ActiveTexture(TextureUnit.Texture1);
    //    GL.BindTexture(TextureTarget.Texture2D, textDepthTex);
    //    GL.CopyTexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 0, 0, width, height); // (260319Ch) Snapshot the mesh depth prepass so text visibility can be judged from the label anchor
    //    GL.ActiveTexture(TextureUnit.Texture0);
    //}
    //
    //private void bindPpllTextDepthTexture()
    //{
    //    if (TextProgram < 1 || textDepthTex == 0 || !programLocations.TryGetValue(TextProgram, out var locations))
    //        return;
    //
    //    GL.UseProgram(TextProgram);
    //    if (locations.DepthTexture != -1)
    //        GL.Uniform1(locations.DepthTexture, 1);
    //    if (locations.UseAnchorVisibility != -1)
    //        GL.Uniform1(locations.UseAnchorVisibility, 1);
    //
    //    GL.ActiveTexture(TextureUnit.Texture1);
    //    GL.BindTexture(TextureTarget.Texture2D, textDepthTex);
    //    GL.ActiveTexture(TextureUnit.Texture0);
    //}

    private void initPostProcessTexture()
    {
        if (PostProcessProgram < 1 || postProcessColorTex != 0)
            return;

        GL.GenTextures(1, out postProcessColorTex);
        ensurePostProcessTextureSize();
    }

    private void ensurePostProcessTextureSize()
    {
        if (postProcessColorTex == 0 || glControl == null)
            return;

        // 260529Cl 変更: ClientSize → 実 back buffer 基準 (FXAA テクスチャは back buffer と同サイズが必要)
        var (rtW, rtH) = getRenderTargetPixels();
        var width = Math.Min(rtW, MaxWidth);
        var height = Math.Min(rtH, MaxHeight);
        if (width <= 0 || height <= 0)
            return;
        if (postProcessTextureWidth == width && postProcessTextureHeight == height)
            return;

        // 260529Cl 追加 (診断用): 再作成のたびに old → new の遷移をログ
        if (_glLog)
            OpenTK.GLControl.GLDebugLog.Log(this.Name, "ppTexRecreate",
                $"[inner={glControl.Name}] {postProcessTextureWidth}x{postProcessTextureHeight} -> {width}x{height}");

        // (260319Ch) 旧案: MaxWidth/MaxHeight 固定 texture に部分コピーしていたため、最終表示で左下に縮んで見えた
        GL.BindTexture(TextureTarget.Texture2D, postProcessColorTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero); // (260319Ch) FXAA texture tracks the actual viewport size so UV=0..1 maps to the copied scene
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        postProcessTextureWidth = width;
        postProcessTextureHeight = height;
    }

    private bool shouldApplyPostAntiAliasing()
    {
        return PostAntiAliasing == PostAntiAliasingModes.FXAA
            && PostProcessProgram > 0
            && postProcessColorTex != 0
            && FragShader != FragShaders.ZSORT; // (260319Ch) ZSORT は window-system MSAA を維持し、PPLL/DDP のみ post AA を使う
    }

    private void copyPostProcessColorTexture()
    {
        if (!shouldApplyPostAntiAliasing() || glControl == null)
            return;

        ensurePostProcessTextureSize();
        // 260529Cl 変更: ClientSize → 実 back buffer 基準 (CopyTexSubImage2D は back buffer ピクセル単位)
        var (rtW, rtH) = getRenderTargetPixels();
        var width = Math.Min(rtW, MaxWidth);
        var height = Math.Min(rtH, MaxHeight);
        if (width <= 0 || height <= 0)
            return;

        GL.ReadBuffer(ReadBufferMode.Back);
        GL.ActiveTexture(TextureUnit.Texture4);
        GL.BindTexture(TextureTarget.Texture2D, postProcessColorTex);
        GL.CopyTexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 0, 0, width, height); // (260319Ch) Copy the finished scene once, then run FXAA on that texture
        GL.ActiveTexture(TextureUnit.Texture0);
    }

    private void bindPostProcessSceneTexture()
    {
        if (PostProcessProgram < 1 || postProcessColorTex == 0 || !programLocations.TryGetValue(PostProcessProgram, out var locations))
            return;

        GL.UseProgram(PostProcessProgram);
        if (locations.SceneTexture != -1)
            GL.Uniform1(locations.SceneTexture, 4);
        GL.ActiveTexture(TextureUnit.Texture4);
        GL.BindTexture(TextureTarget.Texture2D, postProcessColorTex);
        GL.ActiveTexture(TextureUnit.Texture0);
    }

    private void resolvePostAntiAliasing()
    {
        if (!shouldApplyPostAntiAliasing())
            return;

        copyPostProcessColorTexture();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        // 260529Cl 変更: 実 back buffer サイズで Viewport を張る (ARM 環境の ClientSize ズレ対策)
        var (vpW, vpH) = getRenderTargetPixels();
        GL.Viewport(0, 0, vpW, vpH);
        GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(false);
        GL.Disable(EnableCap.Blend);
        GL.ColorMask(true, true, true, true);
        GL.Clear(ClearBufferMask.ColorBufferBit);
        applyFrameUniforms(PostProcessProgram);
        bindPostProcessSceneTexture();
        renderFullscreenQuad(PostProcessProgram);
    }

    private void bindDdpTextures(uint depthTexture = 0, uint frontTexture = 0, uint backTexture = 0)
    {
        if (Program < 1 || !programLocations.TryGetValue(Program, out var locations))
            return;

        GL.UseProgram(Program);

        if (locations.DepthBlenderTexture != -1)
        {
            GL.Uniform1(locations.DepthBlenderTexture, 1);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, depthTexture);
        }

        if (locations.FrontBlenderTexture != -1)
        {
            GL.Uniform1(locations.FrontBlenderTexture, 2);
            GL.ActiveTexture(TextureUnit.Texture2);
            GL.BindTexture(TextureTarget.Texture2D, frontTexture);
        }

        if (locations.BackBlenderTexture != -1)
        {
            GL.Uniform1(locations.BackBlenderTexture, 3);
            GL.ActiveTexture(TextureUnit.Texture3);
            GL.BindTexture(TextureTarget.Texture2D, backTexture);
        }

        GL.ActiveTexture(TextureUnit.Texture0);
    }

    private int getProgramForObject(GLObject obj)
    {
        if (TextProgram > 0 && obj is TextObject && FragShader != FragShaders.PPLL)
            return TextProgram;
        // (260319Ch) text は専用 program を維持するが、PPLL だけは main program の linked-list を読んで半透明遮蔽込みで再合成する
        return Program;
    }

    #endregion ロード関連

    #region Shader Storage の初期化
    /// <summary>261209Cl 追加: MaxWidth・MaxHeight・NodeCoefficient で大きさが決まる PPLL・DDP の資源を捨てる (作り直しの前に。glControl が current のときに呼ぶ)。
    /// 名前 0 の削除は GL が黙って無視するので、まだ作っていない資源があってもよい</summary>
    private void releaseSizedResources()
    {
        GL.DeleteBuffers(2, buffers);
        GL.DeleteBuffer(clearBuf);
        GL.DeleteTexture(headPtrTex);
        GL.DeleteTexture(textDepthTex);
        GL.DeleteFramebuffer(textDepthFbo);
        GL.DeleteFramebuffers(2, ddpFramebuffers);
        GL.DeleteTextures(2, ddpDepthTextures);
        GL.DeleteTexture(ddpFrontBlenderTexture);
        GL.DeleteTexture(ddpBackBlenderTexture);
        GL.DeleteQuery(ddpQuery);
        buffers[0] = buffers[1] = ddpDepthTextures[0] = ddpDepthTextures[1] = 0;
        ddpFramebuffers[0] = ddpFramebuffers[1] = textDepthFbo = ddpQuery = 0;
        clearBuf = headPtrTex = textDepthTex = ddpFrontBlenderTexture = ddpBackBlenderTexture = 0;
    }

    private void initShaderStorage()
    {
        glControl.MakeCurrent();

        GL.GenBuffers(2, buffers);
        //var maxNodes = (uint)(NodeCoefficient * MaxWidth * MaxHeight); // 261209Cl 変更前 (nodeSize の宣言の後へ移した)
        var nodeSize = 5 * sizeof(float) + sizeof(uint); // The size of a linked list node
        // 261209Cl 変更 (ReciPro issue #75): 処理系が保証する SSBO の大きさ (GL_MAX_SHADER_STORAGE_BLOCK_SIZE、GL 4.3 の仕様の最小は 2^27 = 128 MiB) と
        //  BufferData の int の上限で頭を抑える。あふれた断片はシェーダが nodeIdx < MaxNodes で捨てる (描かれないだけで壊れない)
        GL.GetInteger64((GetPName)0x90DE, out long maxBlockSize); // GL_MAX_SHADER_STORAGE_BLOCK_SIZE (OpenTK の GetPName には無い)
        var requestedNodes = (long)NodeCoefficient * MaxWidth * MaxHeight;
        //var maxNodes = (uint)Math.Min(requestedNodes, Math.Min(maxBlockSize > 0 ? maxBlockSize : int.MaxValue, int.MaxValue) / nodeSize); // 261209Cl 変更前
        //if (_glLog)
        //    OpenTK.GLControl.GLDebugLog.Log(Name, "PPLL/storage",
        //        $"NodeCoefficient={NodeCoefficient} Max={MaxWidth}x{MaxHeight} requested={requestedNodes} nodes ({requestedNodes * nodeSize / 1048576.0:f1} MiB) " +
        //        $"GL_MAX_SHADER_STORAGE_BLOCK_SIZE={maxBlockSize} ({maxBlockSize / 1048576.0:f1} MiB) allocated={maxNodes} nodes ({(long)maxNodes * nodeSize / 1048576.0:f1} MiB)");
        // 261209Cl 変更 (codex2 の指摘、作者の決定「確保量は据え置き」): シェーダの NodeType {vec4 color; float depth; uint next;} は std430 の配列で 1 要素 32 B
        //  (vec4 を含む構造体は 16 B 境界にそろい、24 B が 32 B に切り上がる)。旧は 24 B で数えていたので、MaxNodes がバッファに入る数の 4/3 倍になり、
        //  断片が容量の 3/4 を超えるとバッファの外へ書いていた。確保するバイト数は旧どおり (要求ノード数 × 24 B、上限で頭打ち) とし、MaxNodes をそのバイト数 ÷ 32 B にする
        const int nodeStride = 32; // std430 での NodeType の配列の間隔 (RECIPRO_GLDIAG のログに GL が答える値も出す)
        var bufferBytes = Math.Min(requestedNodes * nodeSize, Math.Min(maxBlockSize > 0 ? maxBlockSize : int.MaxValue, int.MaxValue));
        var maxNodes = (uint)(bufferBytes / nodeStride);
        if (_glLog)
            OpenTK.GLControl.GLDebugLog.Log("GL_STAGE", $"PPLL #{CacheKey} storage",
                $"name={Name} NodeCoefficient={NodeCoefficient} Max={MaxWidth}x{MaxHeight} requested={requestedNodes} nodes x {nodeSize} B = {requestedNodes * nodeSize / 1048576.0:f1} MiB, " +
                $"GL_MAX_SHADER_STORAGE_BLOCK_SIZE={maxBlockSize} ({maxBlockSize / 1048576.0:f1} MiB) -> MaxNodes={maxNodes} x {nodeStride} B = {(long)maxNodes * nodeStride / 1048576.0:f1} MiB");

        // Our atomic counter
        GL.BindBufferBase(BufferRangeTarget.AtomicCounterBuffer, 0, buffers[CounterBuffer]);
        GL.BufferData(BufferTarget.AtomicCounterBuffer, sizeof(uint), IntPtr.Zero, BufferUsageHint.DynamicDraw);

        // The buffer for the head pointers, as an image texture
        GL.GenTextures(1, out headPtrTex);
        GL.BindTexture(TextureTarget.Texture2D, headPtrTex);
        GL.TexStorage2D(TextureTarget2d.Texture2D, 1, SizedInternalFormat.R32ui, MaxWidth, MaxHeight);
        GL.BindImageTexture(0, headPtrTex, 0, false, 0, TextureAccess.ReadWrite, SizedInternalFormat.R32ui);

        GL.GenTextures(1, out textDepthTex);
        GL.BindTexture(TextureTarget.Texture2D, textDepthTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.DepthComponent24, MaxWidth, MaxHeight, 0, PixelFormat.DepthComponent, PixelType.Float, IntPtr.Zero); // (260319Ch) Copy the PPLL mesh depth prepass so text can decide visibility from one anchor sample
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        // 260319Cl depth-only FBO: prepass renders directly into textDepthTex so no CopyTexSubImage2D is needed
        GL.GenFramebuffers(1, out textDepthFbo);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, textDepthFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, (int)textDepthTex, 0);
        GL.DrawBuffer(DrawBufferMode.None); // 260319Cl depth-only FBO needs no color buffer
        GL.ReadBuffer(ReadBufferMode.None);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0); // 260319Cl back to default framebuffer

        // The buffer of linked lists
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 0, buffers[LinkedListBuffer]);
        //GL.BufferData(BufferTarget.ShaderStorageBuffer, (int)(maxNodes * nodeSize), IntPtr.Zero, BufferUsageHint.DynamicDraw); // 261209Cl 変更前
        // 261209Cl 変更: 要素の間隔は 32 B。確保できたかを GL_BUFFER_SIZE で確かめ (メモリの足りない機械では GL_OUT_OF_MEMORY で確保されないことがある)、
        //  足りなければ半分にして試し直す (32 MiB まで)。MaxNodes は実際に確保できた大きさから決める (0 ならシェーダは何も書かない)
        int allocatedBytes;
        while (true)
        {
            GL.BufferData(BufferTarget.ShaderStorageBuffer, (int)((long)maxNodes * nodeStride), IntPtr.Zero, BufferUsageHint.DynamicDraw);
            GL.GetBufferParameter(BufferTarget.ShaderStorageBuffer, BufferParameterName.BufferSize, out allocatedBytes);
            if (allocatedBytes >= (long)maxNodes * nodeStride || maxNodes <= (1u << 20))
                break;
            maxNodes /= 2;
        }
        maxNodes = (uint)Math.Min(maxNodes, Math.Max(allocatedBytes, 0) / nodeStride);
        if (_glLog) // 261209Cl 追加 (診断用): 確保できたか (GL のエラー・実際の大きさ) と、GL が答える配列の間隔
        {
            var error = GL.GetError();
            int[] strideFromGl = [-1];
            var nodeIndex = GL.GetProgramResourceIndex(Program, ProgramInterface.BufferVariable, "nodes[0].color");
            if (nodeIndex != -1)
                GL.GetProgramResource(Program, ProgramInterface.BufferVariable, nodeIndex, 1, [ProgramProperty.TopLevelArrayStride], 1, out _, strideFromGl);
            OpenTK.GLControl.GLDebugLog.Log("GL_STAGE", $"PPLL #{CacheKey} storage", $"BufferData error={error} GL_BUFFER_SIZE={allocatedBytes} MaxNodes={maxNodes} GL_TOP_LEVEL_ARRAY_STRIDE={strideFromGl[0]}");
        }
        //GL.Uniform1(GL.GetUniformLocation(Program, "MaxNodes"), maxNodes); // 261209Cl 変更前
        // 261209Cl 変更: Render の中から呼ぶようになり、いま使っている program が Program とは限らない。
        //  ⚠ OpenTK に (int, int, uint) の版は無く、program を int のまま渡すと (int, int, float) が選ばれて uint の uniform に float を送り、GL のエラーで MaxNodes が 0 のまま (何も描かれない)。
        //  program を uint にして (uint, int, uint) = glProgramUniform1ui を使う
        GL.ProgramUniform1((uint)Program, GL.GetUniformLocation(Program, "MaxNodes"), maxNodes);
        var headPtrClearBuf = GC.AllocateUninitializedArray<uint>(MaxWidth * MaxHeight); // (260320Ch) uint[] を直接確保して余計な変換を避ける
        Array.Fill(headPtrClearBuf, uint.MaxValue); // (260320Ch) head pointer のクリア値 0xFFFFFFFF をまとめて初期化する
        GL.GenBuffers(1, out clearBuf);
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, clearBuf);
        GL.BufferData(BufferTarget.PixelUnpackBuffer, headPtrClearBuf.Length * sizeof(uint), headPtrClearBuf, BufferUsageHint.StaticDraw);
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0); // (260319Ch) 初回 PPLL 切替前の text texture upload が PBO 経由に化けないよう unbind しておく
        GL.BindTexture(TextureTarget.Texture2D, 0); // (260319Ch) PPLL の補助 texture bind を通常描画へ持ち越さない
    }

    private void initDualDepthPeeling()
    {
        glControl.MakeCurrent();

        GL.GenFramebuffers(2, ddpFramebuffers);
        GL.GenTextures(2, ddpDepthTextures);

        for (int i = 0; i < ddpDepthTextures.Length; i++)
        {
            GL.BindTexture(TextureTarget.Texture2D, ddpDepthTextures[i]);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rg32f, MaxWidth, MaxHeight, 0, PixelFormat.Rg, PixelType.Float, IntPtr.Zero); // (260319Ch) DDP の min/max depth ping-pong
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        }

        GL.GenTextures(1, out ddpFrontBlenderTexture);
        GL.BindTexture(TextureTarget.Texture2D, ddpFrontBlenderTexture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f, MaxWidth, MaxHeight, 0, PixelFormat.Rgba, PixelType.Float, IntPtr.Zero); // (260319Ch) Front accumulation keeps premultiplied RGB + remaining transmittance
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        GL.GenTextures(1, out ddpBackBlenderTexture);
        GL.BindTexture(TextureTarget.Texture2D, ddpBackBlenderTexture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f, MaxWidth, MaxHeight, 0, PixelFormat.Rgba, PixelType.Float, IntPtr.Zero); // (260319Ch) Back accumulation is blended over the background each peel pass
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        for (int i = 0; i < ddpFramebuffers.Length; i++)
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, ddpFramebuffers[i]);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, (int)ddpDepthTextures[i], 0);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1, TextureTarget.Texture2D, (int)ddpFrontBlenderTexture, 0);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment2, TextureTarget.Texture2D, (int)ddpBackBlenderTexture, 0);
        }

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        GL.GenQueries(1, out ddpQuery); // (260319Ch) 既定では使わないが、開発用に occlusion query path は残しておく
    }

    private void clearDdpDepthAttachment(int framebufferIndex)
    {
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, ddpFramebuffers[framebufferIndex]);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ClearColor(-1f, -1f, 0f, 0f);
        GL.Clear(ClearBufferMask.ColorBufferBit);
        GL.DrawBuffers(ddpDepthDrawBuffers.Length, ddpDepthDrawBuffers);
    }

    private void clearDdpAccumulationAttachments()
    {
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, ddpFramebuffers[0]);

        GL.DrawBuffer(DrawBufferMode.ColorAttachment1);
        GL.ClearColor(0f, 0f, 0f, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit);

        var bg = BackgroundColor;
        GL.DrawBuffer(DrawBufferMode.ColorAttachment2);
        GL.ClearColor(bg.R, bg.G, bg.B, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit);

        GL.DrawBuffers(ddpPeelDrawBuffers.Length, ddpPeelDrawBuffers);
    }

    private void enableDdpBlendState()
    {
        GL.Enable(EnableCap.Blend);
        GL.BlendEquationSeparate(0, BlendEquationMode.Max, BlendEquationMode.Max);
        GL.BlendFuncSeparate(0, BlendingFactorSrc.One, BlendingFactorDest.One, BlendingFactorSrc.One, BlendingFactorDest.One);

        GL.BlendEquationSeparate(1, BlendEquationMode.FuncAdd, BlendEquationMode.FuncAdd);
        GL.BlendFuncSeparate(1, BlendingFactorSrc.DstAlpha, BlendingFactorDest.One, BlendingFactorSrc.Zero, BlendingFactorDest.OneMinusSrcAlpha); // (260319Ch) Front accumulation uses under blending

        GL.BlendEquationSeparate(2, BlendEquationMode.FuncAdd, BlendEquationMode.FuncAdd);
        GL.BlendFuncSeparate(2, BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha, BlendingFactorSrc.Zero, BlendingFactorDest.One); // (260319Ch) Back accumulation uses regular over blending while alpha stays opaque
    }

    /// <summary>
    /// 260717Cl 追加: fullscreen quad の GPU バッファを program ごとに一度だけ生成して使い回す。
    /// 従来は描画のたびに Generate() が新しい VBO/VAO/EBO を生成しており、PPLL/DDP/FXAA で毎フレーム
    /// GPU リソースがリークしていた。program ごとに VAO を分けるのは、PPLL main program と FXAA program で
    /// attribute location が異なり得るため。
    /// </summary>
    private void ensureQuadBuffers(int program)
    {
        if (quad == null)
            return;
        if (quadBuffers.TryGetValue(program, out var buffers))
        {
            quad.Obj = buffers;
            quad.Program = program;
            quad.ContextKey = CacheKey;
        }
        else
        {
            quad.Generate(program, CacheKey);
            quadBuffers[program] = quad.Obj;
        }
    }

    private void renderFullscreenQuad(int program)
    {
        if (program < 1 || quad == null || !programLocations.TryGetValue(program, out var locations))
            return;

        GL.UseProgram(program);
        GL.UniformMatrix4(locations.ViewMatrix, false, ref m4id);
        GL.UniformMatrix4(locations.ProjMatrix, false, ref m4id);
        GL.UniformMatrix4(locations.WorldMatrix, false, ref m4id);
        ensureQuadBuffers(program); // 260717Cl 変更: 毎フレームの再 Generate をやめ、生成済みバッファへ切り替える
        quad.Render(null);
    }
    #endregion Shader Storage の初期化
    #endregion

    #region GlObjectの追加/削除
    public void MakeCurrent() => glControl?.MakeCurrent(); // 260420Cl DisablingOpenGL 時は glControl が null のため null 条件演算子でガード

    public void AddObjects(GLObject obj)
    {
        if (Program < 1) return;
        glControl.MakeCurrent();
        (obj as TextObject)?.AcquireTexture(); // 261231Cl 追加: 一度消した文字をもう一度登録したとき、テクスチャを使用中に戻す
        obj.Generate(getProgramForObject(obj), CacheKey); // (260319Ch) text は専用 program に転送しつつ context key を保持する
        glObjects.Add(obj);
    }

    public void AddObjects(IEnumerable<GLObject> objs)
    {
        if (Program < 1) return;
        glControl.MakeCurrent();
        var bufferedObjects = objs as IList<GLObject> ?? objs.ToList(); // (260319Ch) 遅延列挙の二重走査を避ける
        if (bufferedObjects.Count == 0)
            return;
        var meshObjects = new List<GLObject>(bufferedObjects.Count);
        List<GLObject> textObjects = null;
        foreach (var obj in bufferedObjects)
        {
            (obj as TextObject)?.AcquireTexture(); // 261231Cl 追加
            if (getProgramForObject(obj) == Program)
            {
                meshObjects.Add(obj);
            }
            else
            {
                textObjects ??= [];
                textObjects.Add(obj);
            }
        }

        if (meshObjects.Count > 0)
            GLObject.Generate(Program, meshObjects, CacheKey);
        if (textObjects != null && textObjects.Count > 0)
            GLObject.Generate(TextProgram, textObjects, CacheKey); // (260319Ch) text は ZSORT 専用 fragment shader へまとめて転送
        glObjects.AddRange(bufferedObjects);
    }
    public void Replace(int i, GLObject obj)
    {
        if (Program < 1 || glObjects.Count == 0) return;
        glControl.MakeCurrent();

        if (i < glObjects.Count)
        {
            obj.Generate(getProgramForObject(obj), CacheKey);
            (glObjects[i] as TextObject)?.ReleaseTexture(); // 261231Cl 追加 (次の行も)
            (obj as TextObject)?.AcquireTexture();
            glObjects[i] = obj;
        }
    }

    public void DeleteObjects(GLObject obj)
    {
        if (Program < 1) return;
        glControl.MakeCurrent();
        //obj.Dispose(); // 261231Cl 変更前
        //glObjects.Remove(obj);
        // 261231Cl 変更: 既定の球・円柱と同じ文字は、GPU のデータを共有している。残りの物が使っている間は消さない (1 個だけ消すと、残りも描けなくなっていた)
        glObjects.Remove(obj);
        (obj as TextObject)?.ReleaseTexture();
        if (!glObjects.Exists(o => o.Obj.VAO == obj.Obj.VAO))
            obj.Dispose();
    }

    public void DeleteAllObjects()
    {
        if (Program < 1 || glObjects.Count == 0) return;
        
        glControl.MakeCurrent();
        var disposedVaos = new HashSet<int>(); // (260319Ch) PLINQ + Distinct の代わりに単純な重複除去で十分
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (disposedVaos.Add(obj.Obj.VAO))
                obj.Dispose();
        }
        TextObject.ClearContextCache(CacheKey); // (260319Ch) transparency mode 切替時に text texture cache を必ず作り直す
        foreach (var obj in glObjects) // 261231Cl 追加: 上の片付けの後で外す。すぐに登録し直されなければ、次に消すときにテクスチャも消える
            (obj as TextObject)?.ReleaseTexture();
        glObjects.Clear();
    }


    #endregion

    #region クリップ操作

    /// <summary>Clipをセットする。nullをセットした場合はクリップが無効化される</summary>
    public void SetClip(Clip clip)
    {
        if (Program < 1 || glControl == null) return; // 260420Cl 追加 DisablingOpenGL 時の二次的 NullReferenceException を回避
        glControl.MakeCurrent();
        Clip?.ReleasePlanes(CacheKey); // 261216Cl 追加: 前の Clip の断面の面の VAO・buffer を消す (G03。従来は描き直すたびに漏れていた)
        Clip = clip;
        //clip?.Generate(Program); // 261216Cl 変更前
        clip?.Generate(Program, contextKey: CacheKey); // 261216Cl 変更: 断面の面をこの窓の context key で登録する (G01)
        if (TextProgram > 0)
            clip?.Generate(TextProgram, false); // (260319Ch) text も clip distance を使えるよう uniform location を登録する
    }

    #endregion

    #region レンダリング
    public bool SkipRendering = false;

    public void Render()
    {
        // 260529Cl 追加: 早期 return より前に Render 入口を必ずログ。フィルタリングを回避するため Name が target でなくとも記録できるよう、
        // setProjMatrix と同じく postAssign 経由で間接的に呼ばれることを示すため明示的な evt 名を使う。
        // _renderLogCount が大きく増えても 200 回までは出すことで、初期化の全 Render 呼び出しを観測する。
        if (_glLog && _renderLogCount < 200)
        {
            var nameForLog = string.IsNullOrEmpty(this.Name) ? "<empty>" : this.Name;
            // 必ず target にヒットさせるため、glControlReciProObjects 等の target 名と合わない場合は parent 経由で再解決する。
            // ただし Render は GLControlAlpha (UserControl) の this なので、this.Parent は groupBox 等になり target にならない可能性がある。
            // よってここでは固定 sentinel 名 "RENDER_PROBE" を使って常時 target にヒットさせる方針に切り替える。
            OpenTK.GLControl.GLDebugLog.Log("RENDER_PROBE", $"Render#{_renderLogCount}",
                $"thisName={nameForLog} [inner={glControl?.Name ?? "<null>"}] InvokeRequired={InvokeRequired} SkipRendering={SkipRendering} Program={Program} glObjCount={glObjects?.Count ?? -1}");
            _renderLogCount++;
        }

        if (InvokeRequired)//別スレッドから呼び出されたとき Invokeして呼びなおす
        {
            Invoke(renderAction); // (260319Ch) 毎回ラムダを作らず既存 delegate を再利用
            return;
        }

        if (SkipRendering || Program < 1)
            return;

        glControl.MakeCurrent();

        logGlRendererOnce(); // 260529Cl 追加 (診断用): GL_VENDOR/RENDERER/VERSION を 1 回だけ記録
        if (_glDiagBands) // 260529Cl 追加 (診断用): RECIPRO_GLDIAG=bands のとき通常描画をやめてカラーバンド診断に置換
        {
            renderArmDiagnostic();
            return;
        }

        // 260529Cl 追加: Render 入口を通過した後 (MakeCurrent 済) の状態
        if (_glLog && _renderLogCount2 < 3)
        {
            var fbDiag = glControl.FramebufferPixelSize;
            OpenTK.GLControl.GLDebugLog.Log(this.Name, $"Render#{_renderLogCount2}/pass",
                $"[inner={glControl.Name}] hasObj={hasRenderableObject()} fb=({fbDiag.Width},{fbDiag.Height}) cs=({glControl.ClientSize.Width},{glControl.ClientSize.Height}) ppTex=({postProcessTextureWidth},{postProcessTextureHeight}) FragShader={FragShader}");
            _renderLogCount2++;
        }

        if (glObjects.Count == 0 || !hasRenderableObject())
        {
            // 260529Cl 追加: ARM (GLOn12/Mesa d3d12) では最初の実コンテンツ描画まで空描画の Clear/SwapBuffers を抑止し、
            // DXGI swapchain の最初の生成を最終サイズで行わせる (小サイズで生成されると高さ方向の ResizeBuffers が効かず固定化する)。
            // 実コンテンツ描画後 (_hasRenderedContent) は swapchain が確保済みなので通常どおりクリアする。詳細は調査書参照。
            if (_isArm64 && !_hasRenderedContent)
                return;
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            GL.ClearColor(BackgroundColor);
            if (!renderingForBitmapCapture)
                glControl.SwapBuffers();//swap // (260523Ch) キャプチャ用描画は back buffer を保持して ReadPixels する
            return;
        }
        _hasRenderedContent = true; // 260529Cl 追加: 実コンテンツ描画に到達 (ARM の swapchain 遅延生成を以後解除)
        // 261231Cl 追加: 描く範囲が PPLL・DDP の作業用の画面より大きければ、256 画素の単位で広げて作り直す
        //  (旧は 2560×1440 より大きいウィンドウで、左下の 2560×1440 だけを全体に引き伸ばして表示していた)
        if (FragShader != FragShaders.ZSORT)
        {
            var (needW, needH) = getRenderTargetPixels();
            if (needW > MaxWidth) MaxWidth = (needW + 255) / 256 * 256;
            if (needH > MaxHeight) MaxHeight = (needH + 255) / 256 * 256;
        }
        // 261209Cl 追加 (issue #75): PPLL・DDP の部品の最初の 1 枚 (と大きさの資源を作り直す回) は、印を付けて描く (SwapBuffers の後で消す)
        var crashGuarded = FragShader != FragShaders.ZSORT && (sizedResourcesStale || !crashGuardFirstFrameDone);
        if (crashGuarded)
            crashGuardMark("set the viewport and the uniforms");

        // 260529Cl 変更: 実 back buffer サイズで Viewport (ARM 環境の ClientSize ズレ対策)
        var (vpW, vpH) = getRenderTargetPixels();
        GL.Viewport(0, 0, vpW, vpH);
        // 260529Cl 追加 (診断用): driver が Viewport 設定を受理したか readback で確認し、cached/live framebuffer サイズと併記する。
        // GL_VIEWPORT が要求値と食い違えば仮説A、cached と live が食い違えば仮説D の証拠になる。
        if (_glLog && _viewportLogCount < 5)
        {
            GL.GetInteger(GetPName.Viewport, _diagVp);
            var liveFb = glControl.FramebufferPixelSizeLive;
            var cachedFb = glControl.FramebufferPixelSize;
            OpenTK.GLControl.GLDebugLog.Log(this.Name, "Viewport/readback",
                $"requested=({vpW},{vpH}) GL_VIEWPORT=({_diagVp[0]},{_diagVp[1]},{_diagVp[2]},{_diagVp[3]}) " +
                $"cachedFB=({cachedFb.Width},{cachedFb.Height}) liveFB=({liveFb.Width},{liveFb.Height})");
            _viewportLogCount++;
        }
        applyFrameUniforms(Program);
        if (TextProgram > 0)
            applyFrameUniforms(TextProgram);

        // 261209Cl 追加 (ReciPro issue #75): PPLL の linked list (SSBO)・DDP の texture は、最初に中身を描くとき (と大きさの値を変えた後) にここで作る。
        //  旧はコンストラクタで作っていたので、オブジェクト初期化子の NodeCoefficient・MaxWidth・MaxHeight が効かず、常に既定 (10 × 2560 × 1440 → SSBO 844 MiB) だった。
        //  表示されないままの部品 (構造ビューアの PPLL・DDP など) は確保もしない
        if (crashGuarded && sizedResourcesStale) // 261209Cl 追加
            crashGuardMark($"allocate the buffers (NodeCoefficient={NodeCoefficient}, {MaxWidth}x{MaxHeight})");
        if (sizedResourcesStale && FragShader != FragShaders.ZSORT)
        {
            releaseSizedResources();
            if (FragShader == FragShaders.PPLL)
                initShaderStorage();
            else
                initDualDepthPeeling();
            sizedResourcesStale = false;
        }
        if (crashGuarded)
            crashGuardMark("draw the first frame"); // 261209Cl 追加

        if (FragShader == FragShaders.PPLL)//PPLLモードの時
        {
            // (260319Ch) 現案: text は linked-list 生成後に各 glyph pixel だけ scene を再合成して置き換える
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
            GL.ColorMask(true, true, true, true);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);

            //clearBuffers();
            uint zero = 0;
            GL.BindBufferBase(BufferRangeTarget.AtomicCounterBuffer, 0, buffers[CounterBuffer]);
            //GL.BufferSubData(BufferTarget.AtomicCounterBuffer, (IntPtr)0, sizeof(uint), (IntPtr)(&zero)); // 261111Cl 変更前
            GL.BufferSubData(BufferTarget.AtomicCounterBuffer, (IntPtr)0, sizeof(uint), ref zero); // 261111Cl 変更: ref 版 (OpenTK が固定してポインタを渡す。送る 4 バイトは同じ)
            GL.BindBuffer(BufferTarget.PixelUnpackBuffer, clearBuf);
            GL.BindTexture(TextureTarget.Texture2D, headPtrTex);
            // 260529Cl 変更: ClientSize → 実 back buffer 基準 (head pointer の clear 範囲は back buffer ピクセル単位)
            var (hpRtW, hpRtH) = getRenderTargetPixels();
            var headPointerWidth = Math.Min(hpRtW, MaxWidth);
            var headPointerHeight = Math.Min(hpRtH, MaxHeight);
            if (headPointerWidth > 0 && headPointerHeight > 0)
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, headPointerWidth, headPointerHeight, PixelFormat.RedInteger, PixelType.UnsignedInt, IntPtr.Zero); // (260319Ch) Clear only the active viewport region of the head-pointer texture

            // 261231Cl 追加: 不透明な物体の深さを先に書き、その後ろに隠れて見えない断片を linked list に入れない (fragPPLL.c の early_fragment_tests が効く)。
            //  旧は全部の断片を入れていたので、原子の多い結晶では MaxNodes・MAX_FRAGMENTS を超え、手前の原子や結合が描かれなかった
            GLObject.CurrentFragmentRenderPassIndex = passNormalIndex;
            GLObject.CurrentDepthTestEnabled = true;
            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passNormalIndex);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(true);
            GL.Clear(ClearBufferMask.DepthBufferBit);
            GL.ColorMask(false, false, false, false);
            renderObjectsForPpllTextDepthPrepass(opaqueOnly: true);
            GL.ColorMask(true, true, true, true);
            GL.DepthFunc(DepthFunction.Lequal); // 不透明な面そのものは残す

            //pass1();
            GLObject.CurrentFragmentRenderPassIndex = passPpll1Index; // (260319Ch) scene draw ごとに passPPLL1 を再設定できるよう保持
            //GLObject.CurrentDepthTestEnabled = false; // (260319Ch) linked-list への書き込み本体は depth test 無効 // 261231Cl 変更前
            GLObject.CurrentDepthTestEnabled = true; // 261231Cl 変更: 上で書いた深さと比べる (深さは書かない)
            GLObject.CurrentDepthWriteEnabled = false; // 261231Cl 追加
            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passPpll1Index);
            //GL.Disable(EnableCap.DepthTest); // 261231Cl 変更前
            GL.Enable(EnableCap.DepthTest); // 261231Cl 変更
            GL.DepthMask(false);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            renderObjects(includeTextObjects: false, includeNonTextObjects: true); // (260319Ch) text は linked-list から外し、後段 overlay で描く

            GLObject.CurrentDepthTestEnabled = false; // 261231Cl 追加 (4 行): この後は深さを使わない
            GLObject.CurrentDepthWriteEnabled = true;
            GL.DepthFunc(DepthFunction.Less);
            GL.Disable(EnableCap.DepthTest);

            //pass2();
            GL.MemoryBarrier(
                MemoryBarrierFlags.ShaderStorageBarrierBit |
                MemoryBarrierFlags.ShaderImageAccessBarrierBit |
                MemoryBarrierFlags.AtomicCounterBarrierBit); // (260319Ch) PPLL pass2 で SSBO / image / atomic counter の更新を確実に可視化する
            GLObject.CurrentFragmentRenderPassIndex = passPpll2Index; // (260319Ch) fullscreen quad でも pass2 を維持する
            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passPpll2Index);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            var locations = programLocations[Program];
            GL.UniformMatrix4(locations.ViewMatrix, false, ref m4id);
            GL.UniformMatrix4(locations.ProjMatrix, false, ref m4id);
            GL.UniformMatrix4(locations.WorldMatrix, false, ref m4id);
            // 260717Cl 変更: 従来はここで毎フレーム quad.Generate() しており、VBO/VAO/EBO が毎フレームリークしていた。
            // 当時の「Generateしておかないと、うまく描画できない」という観察の原因は未確定だが (location cache が
            // context 非対応だった頃の VAO 混線が疑わしい)、program 別の生成済みバッファへ切り替える方式で再発を防ぐ。
            ensureQuadBuffers(Program);
            quad?.Render(null);// Draw a screen filler

            if (hasRenderableTextObject())
            {
                applyFrameUniforms(Program); // (260319Ch) main PPLL program で glyph pixel ごとに linked-list を再合成する
                GLObject.CurrentFragmentRenderPassIndex = passPpllTextIndex;
                GLObject.CurrentDepthTestEnabled = false;
                GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passPpllTextIndex);
                GL.Disable(EnableCap.StencilTest);
                GL.Disable(EnableCap.CullFace);
                GL.Disable(EnableCap.DepthTest);
                GL.DepthMask(false);
                GL.ColorMask(true, true, true, true);
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                GL.Disable(EnableCap.Blend); // (260319Ch) shader が最終色を直接再計算するので framebuffer blend は不要
                renderObjects(includeTextObjects: true, includeNonTextObjects: false); // (260319Ch) 半透明前景を含む scene + label をそのピクセルだけ再構成する
            }

            GLObject.CurrentFragmentRenderPassIndex = -1; // (260319Ch) PPLL draw 完了後に共有 state を戻す
        }
        else if (FragShader == FragShaders.DDP)
        {
            var renderTextOverlay = hasRenderableTextObject();

            if (renderTextOverlay)
            {
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
                GLObject.CurrentFragmentRenderPassIndex = passDdpInitIndex;
                GLObject.CurrentDepthTestEnabled = true; // (260319Ch) DDP 後の text overlay 用に通常の depth prepass を別で持つ
                GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passDdpInitIndex);
                GL.DepthMask(true);
                GL.Clear(ClearBufferMask.DepthBufferBit);
                GL.ColorMask(false, false, false, false);
                GL.Enable(EnableCap.DepthTest);
                renderObjectsForPpllTextDepthPrepass(); // (260319Ch) DDP でも label 遮蔽は mesh depth prepass を使う
                GL.ColorMask(true, true, true, true);
            }

            clearDdpAccumulationAttachments();

            // 260529Cl 変更: DDP 全 pass で同一の Viewport サイズを使うため、ここで一度だけ実 back buffer サイズを取る
            var (ddpVpW, ddpVpH) = getRenderTargetPixels();

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, ddpFramebuffers[0]);
            GL.Viewport(0, 0, ddpVpW, ddpVpH);
            clearDdpDepthAttachment(0);
            GL.DrawBuffers(ddpDepthDrawBuffers.Length, ddpDepthDrawBuffers);
            GLObject.CurrentFragmentRenderPassIndex = passDdpInitIndex;
            GLObject.CurrentDepthTestEnabled = false; // (260319Ch) DDP の depth interval 更新は custom MAX blend だけで行う
            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passDdpInitIndex);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            enableDdpBlendState(); // (260319Ch) 初期 pass も MAX blend で outer depth interval を作る
            renderObjects(includeTextObjects: false, includeNonTextObjects: true);

            int readIndex = 0;
            int writeIndex = 1;
            for (int peelPass = 0; peelPass < DualDepthPeelingPasses; peelPass++)
            {
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, ddpFramebuffers[writeIndex]);
                GL.Viewport(0, 0, ddpVpW, ddpVpH);
                clearDdpDepthAttachment(writeIndex);
                GL.DrawBuffers(ddpPeelDrawBuffers.Length, ddpPeelDrawBuffers);
                bindDdpTextures(ddpDepthTextures[readIndex], ddpFrontBlenderTexture, ddpBackBlenderTexture);

                GLObject.CurrentFragmentRenderPassIndex = passDdpPeelIndex;
                GLObject.CurrentDepthTestEnabled = false;
                GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passDdpPeelIndex);
                GL.Disable(EnableCap.DepthTest);
                GL.DepthMask(false);
                enableDdpBlendState();

                if (DualDepthPeelingUseOcclusionQuery)
                    GL.BeginQuery(QueryTarget.AnySamplesPassed, ddpQuery); // (260319Ch) 開発用: 空 pass で早期終了したい場合だけ query を使う
                renderObjects(includeTextObjects: false, includeNonTextObjects: true);
                if (DualDepthPeelingUseOcclusionQuery)
                    GL.EndQuery(QueryTarget.AnySamplesPassed);

                if (DualDepthPeelingUseOcclusionQuery)
                {
                    GL.GetQueryObject(ddpQuery, GetQueryObjectParam.QueryResult, out int passHasSamples);
                    if (passHasSamples == 0)
                        break; // (260319Ch) これ以上 peel する層が無いので終了
                }

                (readIndex, writeIndex) = (writeIndex, readIndex);
            }

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
            GL.Viewport(0, 0, ddpVpW, ddpVpH);
            GL.ClearColor(BackgroundColor);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            bindDdpTextures(0, ddpFrontBlenderTexture, ddpBackBlenderTexture);
            GLObject.CurrentFragmentRenderPassIndex = passDdpCompositeIndex;
            GLObject.CurrentDepthTestEnabled = false;
            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref passDdpCompositeIndex);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.Blend);
            renderFullscreenQuad(Program);

            if (renderTextOverlay)
            {
                applyFrameUniforms(TextProgram);
                GL.Disable(EnableCap.StencilTest);
                GL.Disable(EnableCap.CullFace);
                GL.Enable(EnableCap.DepthTest);
                GL.DepthFunc(DepthFunction.Less);
                GL.DepthMask(false);
                GL.ColorMask(true, true, true, true);
                GL.Enable(EnableCap.Blend);
                GL.BlendEquation(BlendEquationMode.FuncAdd);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                GLObject.CurrentDepthTestEnabled = true;
                renderObjects(includeTextObjects: true, includeNonTextObjects: false); // (260319Ch) DDP の text も prepass depth と比較して overlay する
                GL.Disable(EnableCap.Blend);
                GL.DepthFunc(DepthFunction.Less);
            }

            GLObject.CurrentFragmentRenderPassIndex = -1;
        }
        else//Zsortモードの時
        {
            GLObject.CurrentFragmentRenderPassIndex = -1; // (260319Ch) ZSORT 側では PPLL pass index を使わない
            GLObject.CurrentDepthTestEnabled = true; // (260319Ch) ZSORT は通常の depth test + alpha blend
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            GL.ClearColor(BackgroundColor);

            //描画対称に透明なものが一つでもあるとき
            if (requiresTransparencySorting())
                updateTransparentOrder();
            //renderObjects();// draw scene // 261230Cl 変更前
            foreach (var obj in CollectionsMarshal.AsSpan(glObjects)) // 261230Cl 変更: renderObjects() を展開
                obj.Render(Clip);
        }
        if (shouldApplyPostAntiAliasing())
            resolvePostAntiAliasing(); // (260319Ch) PPLL/DDP は最終画像へ 1 回だけ FXAA を掛けてジャギーを和らげる
        if (!renderingForBitmapCapture)
            glControl.SwapBuffers(); // (260523Ch) GenerateBitmap(renderBeforeRead: true) では back buffer の最終画像を直接読む
        // (260319Ch) 毎フレームの強制 GPU 完了待ちは CPU/GPU を直列化してしまうので通常描画では行わない
        if (crashGuarded) // 261209Cl 追加: 最初の 1 枚を描き終えた
        {
            crashGuardFirstFrameDone = true;
            crashGuardMark(null);
        }

        if (!renderingForBitmapCapture)
            Paint?.Invoke(this, new PaintEventArgs(glControlGraphics, glControl.ClientRectangle)); // (260523Ch) キャプチャ専用再描画では副作用を抑える
    }

    private bool hasRenderableObject()
    {
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (obj.Rendered)
                return true;
        }
        return false;
    }

    private bool requiresTransparencySorting()
    {
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (obj.Rendered && (obj.Material.Color.A != 1 || obj is TextObject))
                return true;
        }
        return false;
    }

    private bool hasRenderableTextObject()
    {
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (obj.Rendered && obj is TextObject)
                return true;
        }
        return false;
    }

    private void renderObjectsForPpllTextDepthPrepass(bool opaqueOnly = false) // 261231Cl 変更: opaqueOnly を追加 (完全に不透明な物体だけ)
    {
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (!obj.Rendered || obj is TextObject)
                continue;

            if (opaqueOnly ? obj.Material.Color.A == 1 && obj.UseFixedArgb : obj is Sphere || obj.Material.Color.A >= 0.999f) // (260319Ch) ラベル遮蔽用 prepass では前面の原子球を透明でも必ず深度へ入れる
                obj.Render(Clip); // (260319Ch) 半透明 sphere が前面にあるときも背面ラベルを隠せるようにする
        }
    }

    private void updateTransparentOrder()
    {
        var rot = worldMatrix.Inverted(); // (260319Ch) UI スレッド上の単純ループに戻し、PLINQ の分割/同期コストを避ける
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (obj.Rendered && (obj.Material.Color.A != 1 || obj is TextObject))
            {
                obj.Z = (rot * obj.CircumscribedSphereCenter).Z;
                if (obj is TextObject t)
                    obj.Z += t.Popout;
            }
            else
            {
                obj.Z = double.NegativeInfinity;
            }
        }
        glObjects.Sort((o1, o2) => o1.Z.CompareTo(o2.Z));
    }

    // 261230Cl 変更前: 呼び出し側 (Render の Zsort の分岐) に展開した
    //private void renderObjects()
    //{
    //    foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
    //        obj.Render(Clip);
    //}

    private void renderObjects(bool includeTextObjects, bool includeNonTextObjects)
    {
        foreach (var obj in CollectionsMarshal.AsSpan(glObjects))
        {
            if (obj is TextObject)
            {
                if (includeTextObjects)
                    obj.Render(Clip);
            }
            else if (includeNonTextObjects)
            {
                obj.Render(Clip);
            }
        }
    }
    #endregion

    #region マウス操作
    private Point lastMousePosition = new();

    private void glControl_MouseMove(object sender, MouseEventArgs e)
    {
        MouseMove?.Invoke(sender, e);

        double dx = e.X - lastMousePosition.X, dy = lastMousePosition.Y - e.Y;

        if (e.Button == MouseButtons.Left && AllowMouseRotation)
        {
            double x = e.X - glControl.ClientSize.Width / 2.0, y = e.Y - glControl.Height / 2.0;
            var r = Math.Min(glControl.ClientSize.Width / 2.0, glControl.Height / 2.0);
            if (r * r * 0.7 > x * x + y * y)
            {
                if (RotationMode == RotationModes.Object)
                    WorldMatrix *= Mat4d.CreateRotationX((float)(-dy / 100)) * Mat4d.CreateRotationY((float)(dx / 100));
                else if (RotationMode == RotationModes.View)
                    ViewMatrix *= Mat4d.CreateRotationX((float)(-dy / 100)) * Mat4d.CreateRotationY((float)(dx / 100));
            }
            else
            {
                var lastx = lastMousePosition.X - glControl.ClientSize.Width / 2.0;
                var lasty = lastMousePosition.Y - glControl.ClientSize.Height / 2.0;
                var angle = Math.Atan2(x, y) - Math.Atan2(lastx, lasty);
                if (RotationMode == RotationModes.Object)
                    WorldMatrix *= Mat4d.CreateRotationZ((float)angle);
                else if (RotationMode == RotationModes.View)
                    ViewMatrix *= Mat4d.CreateRotationZ((float)angle);
            }
        }
        else if (e.Button == MouseButtons.Middle && AllowMouseTranslating)
        {
            var shiftX = (float)(ProjWidth / glControl.ClientSize.Width * dx);
            var shiftY = (float)(ProjWidth / glControl.ClientSize.Width * dy);
            ProjCenter = new Vec2d(projCenter.X - shiftX, projCenter.Y - shiftY);
        }
        else if (e.Button == MouseButtons.Right && AllowMouseScaling)
        {
            if ((ModifierKeys & Keys.Control) == Keys.Control && ProjectionMode == ProjectionModes.Perspective)
                SetPerspectiveDistance(viewFrom.Length * (float)(1 + dy * 0.005));
            else
            {
                var coeff = 1 + dy * 0.005;
                if (coeff > 0.5)
                    ProjWidth *= coeff;
            }
        }

        lastMousePosition = new Point(e.X, e.Y);
    }

    private void GlControl_MouseWheel(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.None && AllowMouseScaling)
        {
            var coeff = 1 - e.Delta * 0.0008;
            if (coeff > 0.5)
                ProjWidth *= coeff;
        }

    }

    private void glControl_MouseDown(object sender, MouseEventArgs e)
    {
        MouseDown?.Invoke(this, e);

        if (e.Button == MouseButtons.Right) //260801Cl 追加: 右クリック 3 回判定のためのドラッグ量測定用
            rightMouseDownPoint = e.Location;

        //CTRL+右ダブルクリックは、Orthographic <=> Perspective の切り替え (261230Cl 訂正)
        if (e.Clicks == 2 && e.Button == MouseButtons.Right && (ModifierKeys & Keys.Control) == Keys.Control)
            ProjectionMode = ProjectionMode == ProjectionModes.Orhographic ? ProjectionModes.Perspective : ProjectionModes.Orhographic;
    }

    private void glControl_MouseUp(object sender, MouseEventArgs e)
    {
        MouseUp?.Invoke(sender, e);

        if (e.Button == MouseButtons.Right) //260801Cl 追加
            showContextMenuIfTripleRightClick(e);
    }

    #region 260801Cl 追加: 右クリック 3 回でコンテキストメニューを出す隠し機能 (デバッグ用途。マニュアルには載せない)
    //contextMenuStrip は 2020 年の GLControlAlpha 新設時から Designer に定義され 11 言語ローカライズもされているが、
    //ContextMenuStrip プロパティへの代入も Show() の呼び出しも無く、一度も表示されたことがなかった。
    //単純に ContextMenuStrip へ割り当てると、WinForms は右ボタンを離した時点で WM_CONTEXTMENU を出すため、
    //右ドラッグ = ズーム (glControl_MouseMove の AllowMouseScaling 分岐) を終えるたびにメニューが開いて実用に耐えない。
    //そこで「ドラッグを伴わない右クリックが規定時間内に 3 回続いたとき」だけ自前で表示する。
    //各メニュー項目のハンドラは未実装 (項目は表示されるが機能しない) — 実装は後回しにする方針 (作者判断)。
    private long lastRightClickTick;   //直前の右クリック時刻
    private int rightClickCount;       //連続した右クリックの回数
    private Point rightMouseDownPoint; //右ボタン押下位置 (ドラッグ判定用)

    private void showContextMenuIfTripleRightClick(MouseEventArgs e)
    {
        //ズーム目的の右ドラッグや、Ctrl+右ダブルクリック (投影切替) は数えない
        var drag = SystemInformation.DragSize;
        if (ModifierKeys != Keys.None
            || Math.Abs(e.X - rightMouseDownPoint.X) > drag.Width
            || Math.Abs(e.Y - rightMouseDownPoint.Y) > drag.Height)
        {
            rightClickCount = 0;
            return;
        }

        var tick = Environment.TickCount64;
        rightClickCount = tick - lastRightClickTick <= SystemInformation.DoubleClickTime ? rightClickCount + 1 : 1;
        lastRightClickTick = tick;

        if (rightClickCount >= 3)
        {
            rightClickCount = 0;
            contextMenuStrip.Show(glControl, e.Location);
        }
    }
    #endregion

    #endregion

    #region Perspective distanceの設定
    public void SetPerspectiveDistance(double distance)
    {
        SkipRendering = true;
        distance = Math.Max(distance, 0.01); // 261231Cl 追加: 0 だと視点の向きが失われ (NaN)、距離を戻しても表示が戻らなかった
        viewFrom = viewFrom.Normalized() * distance;
        viewFromF = viewFromF.Normalized() * (float)distance;
        setViewMatrix();
        SkipRendering = false;
        setProjMatrix();

    }
    #endregion

    #region GLControlのイベント

    private void glControl_Paint(object sender, PaintEventArgs e)
    {
        if (DesignMode) return;
        Render();
    }

    private void glControl_Resize(object sender, EventArgs e)
    {
        setProjMatrix();
    }

    #endregion

    #region ビットマップ画像の作成

    /// <summary>
    /// 現在の OpenGL バッファを Bitmap として取得する。
    /// (260523Ch) renderBeforeRead=true は ReciPro の --capture 用経路で、画面外表示後に最新シーンを
    /// SwapBuffers なしで back buffer へ描画し、その直後に ReadPixels する。通常表示の front/back 入れ替えとは
    /// 独立させることで、DrawToBitmap で空白になる OpenGL 領域をフォーム PNG に合成できる。
    /// </summary>
    /// <param name="renderBeforeRead">true の場合、ReadPixels 前に capture 用再描画を行う。</param>
    /// <returns>GL 内容の Bitmap。OpenGL 無効時やサイズ 0 の場合は null。</returns>
    public Bitmap GenerateBitmap(bool renderBeforeRead = false)
    {
        if (Program < 1 || glControl == null) return null; // 260420Cl 追加 DisablingOpenGL 時は null を返す (呼び出し側は null チェックするか操作失敗として扱う)
        if (InvokeRequired)
            //return (Bitmap)Invoke(new Func<Bitmap>(() => GenerateBitmap(renderBeforeRead))); // (260523Ch) GL context 操作を UI thread に寄せる // 261111Cl 変更前
            return Invoke(() => GenerateBitmap(renderBeforeRead)); // (260523Ch) GL context 操作を UI thread に寄せる // 261111Cl 変更: 型付きの Invoke<T> (意味は同じ)
        glControl.MakeCurrent();

        if (renderBeforeRead)
        {
            var previousRenderingForBitmapCapture = renderingForBitmapCapture;
            renderingForBitmapCapture = true;
            try
            {
                Render(); // (260523Ch) SwapBuffers なしで back buffer に最新シーンを描いてから読む
                glControl.MakeCurrent();
                GL.Finish(); // (260523Ch) 非対話 --capture で GPU 完了前に ReadPixels する揺らぎを避ける
            }
            finally
            {
                renderingForBitmapCapture = previousRenderingForBitmapCapture;
            }
        }

        // 260529Cl 変更: ReadPixels は back buffer 単位なので ClientSize ではなく実 back buffer サイズで読む
        var (width, height) = getRenderTargetPixels();
        if (width <= 0 || height <= 0)
            return null;

        var bmp = new Bitmap(width, height); // (260523Ch) capture 用再描画後の back buffer サイズと合わせる
        var data = bmp.LockBits(Rectangle.FromLTRB(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        GL.ReadBuffer(ReadBufferMode.Back); // (260523Ch) Render(swapなし) の出力先である back buffer を明示して読む
        GL.ReadPixels(0, 0, bmp.Width, bmp.Height, PixelFormat.Bgr, PixelType.UnsignedByte, data.Scan0);
        bmp.UnlockBits(data);
        bmp.RotateFlip(RotateFlipType.RotateNoneFlipY);
        return bmp;
    }

    #endregion

    #region Depth Cueingの設定
    private void setDepthCueing()
    {
        glControl.MakeCurrent();
        applyDepthCueing(Program);
        if (TextProgram > 0)
            applyDepthCueing(TextProgram);
        // (260319Ch) uniform 更新直後に Render() するだけなので、ここで同期完了待ちを入れる必要はない
        Render();
    }
    #endregion

}
