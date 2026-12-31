#region using
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using System.Windows.Forms;
using System.Drawing;
using System.Diagnostics; // 260420Cl 追加 静的コンストラクタでの例外ログ出力用
using System.Management;
using System.Threading;
// using ZLinq; // 261111Cl 削除: ZLinq を外したため
#endregion

#region 定義
using V4f = OpenTK.Mathematics.Vector4;
using V4d = OpenTK.Mathematics.Vector4d;
using V3f = OpenTK.Mathematics.Vector3;
using V3d = OpenTK.Mathematics.Vector3d;
using V2f = OpenTK.Mathematics.Vector2;
using V2d = OpenTK.Mathematics.Vector2d;
using C4 = OpenTK.Mathematics.Color4;
using M4d = OpenTK.Mathematics.Matrix4d;
using M4f = OpenTK.Mathematics.Matrix4;
using M3d = OpenTK.Mathematics.Matrix3d;
using PT = OpenTK.Graphics.OpenGL4.PrimitiveType;

#endregion 定義

namespace Crystallography.OpenGL;

#region Vertex 頂点構造体
/// <summary>頂点要素（シェーダの頂点要素と合わせる）</summary>
[StructLayout(LayoutKind.Sequential)] // 260717Cl 追加: Generate() の VertexAttribPointer が前提とするフィールド順・オフセットを保証する
public readonly struct Vertex
{
    /// <summary>0: テクスチャ無しポリゴン. 1: テクスチャ有りポリゴン. 2: 文字列.</summary>
    public readonly int ObjType;

    public readonly int Argb;

    public readonly V3f Position;

    public readonly V3f Normal;

    public readonly V2f Uv;

    /// <summary>テクスチャ無しのポリゴン</summary>
    public Vertex(V3f position, V3f normal, int argb)
    {
        Position = position;
        Normal = normal;
        Argb = argb;
        Uv = V2f.Zero;
        ObjType = 0;
    }

    /// <summary>テクスチャ無しのポリゴン</summary>
    public Vertex(V3f position, int argb)
    {
        Position = position;
        Normal = V3f.Zero;
        Argb = argb;
        Uv = V2f.Zero;
        ObjType = 0;
    }

    public Vertex(V4f position, V3f normal, int argb) : this(new V3f(position), normal, argb) { }


    /// <summary>
    /// 文字列のコンストラクタ
    /// 文字列の場合はNormalが中心座標, Positionは中心からのシフト量(X,Yはピクセル単位、Zはワールド単位で、回転の影響を受けない)を表す. 
    /// </summary>
    public Vertex(V3f position, V3f normal, V2f uv)
    {
        if (GLControlAlpha.DisableTextRendering)
            position = V3f.Zero;
        Position = position;
        Normal = normal;
        Argb = 0;
        Uv = uv;
        ObjType = 2;
    }

    public static readonly int Stride = Marshal.SizeOf<Vertex>();
}
#endregion

#region Enum
public enum DrawingMode { Surfaces = 1, Edges = 2, SurfacesAndEdges = 4, Points = 8, Text = 16 }
#endregion

#region Locationクラス
public class Location
{
    internal int Texture { get; set; } = -1;
    internal int Emission { get; set; } = -1;
    internal int Ambient { get; set; } = -1;
    internal int Diffuse { get; set; } = -1;
    internal int Specular { get; set; } = -1;
    internal int SpecularPower { get; set; } = -1;
    internal int UseFixedArgb { get; set; } = -1;
    internal int FixedArgb { get; set; } = -1;
    internal int IgnoreNormalSides { get; set; } = -1;
    internal int RenderPass { get; set; } = -1;

    internal int PassPPLL1Index = -1;
    internal int PassPPLL2Index = -1;
    internal int PassNormalIndex = -1;
    internal int VertexPathLocation { get; set; } = -1;
    internal int VertexMeshIndex { get; set; } = -1;
    internal int VertexTextIndex { get; set; } = -1;
    internal int FragmentPathLocation { get; set; } = -1;
    internal int FragmentSurfaceIndex { get; set; } = -1;
    internal int FragmentTextIndex { get; set; } = -1;
    internal int Position { get; set; } = -1;
    internal int Normal { get; set; } = -1;
    internal int Argb { get; set; } = -1;

    internal int Uv { get; set; } = -1;
    internal int ObjType { get; set; } = -1;
    internal int ObjectMatrix { get; set; } = -1;
}
#endregion

#region GLObjectクラス (抽象クラス)
/// <summary>OpenGLで描画するオブジェクトを表現する抽象クラス</summary>
//[Guid("71D52F24-787B-4646-AC8E-2910CC38E267")]
public abstract class GLObject
{
    #region static private な フィールド & プロパティ

    private static readonly Dictionary<(int ContextKey, int Program), Location> Location = []; // (260319Ch) 複数 GL context 間で program 番号が衝突しても location を取り違えない
    internal static int CurrentFragmentRenderPassIndex = -1; // (260319Ch) PPLL / DDP の RenderPass も UseProgram 後に毎 draw 明示する
    internal static bool CurrentDepthTestEnabled = true; // (260319Ch) clip 描画後にレンダリング phase ごとの depth test state を復元する
    internal static bool CurrentDepthWriteEnabled = true; // 261231Cl 追加: depth test をしている間、深さも書くか (PPLL の linked list を作る間だけ false)

    private const int sizeOfInt = sizeof(int); // 260717Cl 変更: static readonly → const
    private const int sizeOfUInt = sizeof(uint);
    private static readonly List<(string Product, string Version)> GraphicsInfo;
    private static int serialNumber = 0;
    public static readonly Lock LockObj = new();

    public static float LineWidthStatic = 1f;

    #endregion

    #region internalな フィールド & プロパティ

    internal (int VBO, int VAO, int EBO) Obj;

    internal int Program = -1;
    internal int ContextKey = 0; // (260319Ch) GPU 側 cache を GLControl 単位で分離するための key

    /// <summary>頂点</summary>
    internal Vertex[] Vertices;

    /// <summary>頂点の順番リスト (全てのタイプが連結されている)</summary>
    internal uint[] Indices;

    /// <summary>プリミティブのタイプおよびそのタイプの順番リストの長さ</summary>
    internal (PT Type, int Count)[] Primitives;

    #endregion

    #region publicな フィールド & プロパティ
    
    /// <summary>自由に情報を格納するためのTag</summary>
    public object Tag = null;

    /// <summary>オブジェクトを一意に識別する番号</summary>
    public int SerialNumber;

    /// <summary>物体に外接する外接球の中心座標 (wは常に1にする)</summary>
    public V4d CircumscribedSphereCenter = new(0, 0, 0, 1);

    /// <summary>物体に外接する外接球の半径</summary>
    public double CircumscribedSphereRadius = 0;

    /// <summary>法線方向の正負を無視する</summary>
    public bool IgnoreNormalSides;

    /// <summary>クリップされた場合、断面ポリゴンを描画するかどうか. 初期値はtrue. Polygon(平面)はfalse</summary>
    public bool ShowClippedSection = true;

    /// <summary>描画モード</summary>
    public DrawingMode Mode;

    /// <summary>素材</summary>
    public Material Material;

    /// <summary>線の太さ (edgeを描画する場合)</summary>
    public float LineWidth = 1f;

    /// <summary>描画するかどうか</summary>
    public bool Rendered = true;

    /// <summary>trueの時は(Vertexの色ではなく)Materialクラス中のColorが使われる (261230Cl 訂正)</summary>
    public bool UseFixedArgb = true;

    /// <summary>Z sorting で透明度を計算する時のZを一時期的に格納する変数</summary>
    public double Z;

    /// <summary>物体の回転状態や並進状態を表す.</summary>
    public M4f ObjectMatrix = M4f.Identity;


    #endregion publicなフィールド

    #region コンストラクタ、デストラクタ
    static GLObject()
    {
        //ビデオカード検索
        GraphicsInfo = [];
        // 260420Cl WMI リポジトリ破損等で ManagementException が発生しても静的コンストラクタを通すため try/catch で保護 (GLControlAlpha 側と同じ対策)
        try
        {
            using var searcher = new ManagementObjectSearcher(new SelectQuery("Win32_VideoController")); // (260320Ch) WMI searcher を確実に破棄する
            using var videoControllers = searcher.Get();
            foreach (ManagementObject envVar in videoControllers)
                GraphicsInfo.Add((Convert.ToString(envVar["name"]) ?? string.Empty, Convert.ToString(envVar["DriverVersion"]) ?? string.Empty)); // (260320Ch) null 安全な文字列化へ統一する
        }
        catch (Exception e)
        {
            Debug.WriteLine($"GLObject: WMI Win32_VideoController query failed: {e.Message}");
        }

        var flag = GraphicsInfo.Any(static g => g.Product.Contains("nvidia", StringComparison.OrdinalIgnoreCase) || g.Product.Contains("amd", StringComparison.OrdinalIgnoreCase));
        Cone.Default = (1, flag ? 24 : 16);
        Pipe.Default = (1, flag ? 24 : 16);
        Sphere.DefaultSlices = flag ? 4 : 3;
    }


    public GLObject(Material material, DrawingMode mode)
    {
        Material = material;
        Mode = mode;
        lock (LockObj)
            SerialNumber = serialNumber++;
    }

    public void Dispose()
    {
        Sphere.DefaultDictionary.Remove((ContextKey, Program)); // (260319Ch) 別 context の default VAO を巻き込まない
        Cylinder.DefaultDictionary.Remove((ContextKey, Program));
        if (this is TextObject t)
            //TextObject.DefaultDictionaly.Remove((t.ContextCacheKey, Program, t.TextureNum)); // 261230Cl 変更前
            TextObject.DefaultDictionaly.Remove((t.ContextCacheKey, Program, t.TextureNum, t.Popout)); // 261230Cl 変更: 鍵に浮かせ量を追加 // (260319Ch) text VAO cache は context 単位で破棄する 260717Cl 変更: ContainsKey の事前判定は不要 (Remove は存在しないキーで no-op)
        GL.DeleteBuffers(1, ref Obj.VBO);
        GL.DeleteBuffers(1, ref Obj.EBO);
        GL.DeleteVertexArrays(1, ref Obj.VAO);
    }

    #endregion

    #region 静的メソッド
    /// <summary>静的メソッド. program番号をセットし、各バッファオブジェクトなどGPUに転送する. 描画前に必ず一度実行する必要がある。</summary>
    public static void Generate(int program, IEnumerable<GLObject> objects, int contextKey = 0) // (260319Ch) location / default VAO cache を context ごとに分離
    {
        if (program < 0) return;
        ArgumentNullException.ThrowIfNull(objects);

        if (!Location.TryGetValue((contextKey, program), out var location))
        {
            location = GetLocation(program); // (260319Ch) 同じ program 番号でも別 context なら別 location を持つ
            Location.Add((contextKey, program), location);
        }

        foreach (var o in objects)
        {
            if (o.Vertices is not { Length: > 0 })
                continue;

            o.Program = program;
            o.ContextKey = contextKey; // (260319Ch) Render 時にも context 単位の location cache を引けるよう保持する

            if (o is TextObject t)
            {
                //if (TextObject.DefaultDictionaly.TryGetValue((t.ContextCacheKey, program, t.TextureNum), out var def)) // 261230Cl 変更前
                if (TextObject.DefaultDictionaly.TryGetValue((t.ContextCacheKey, program, t.TextureNum, t.Popout), out var def)) // 261230Cl 変更: 同じ文字でも、浮かせ量が違えば別の VAO にする
                    o.Obj = def;//Defaultテキストであれば、VAO, VBO, EBOをセットしておしまい。
                else
                {
                    GenerateSub(o);
                    //TextObject.DefaultDictionaly.Add((t.ContextCacheKey, program, t.TextureNum), (o.Obj)); // 261230Cl 変更前
                    TextObject.DefaultDictionaly.Add((t.ContextCacheKey, program, t.TextureNum, t.Popout), (o.Obj)); // 261230Cl 変更 // (260319Ch) 別 context の text VAO を誤再利用しない
                }
            }
            else
            {
                Dictionary<(int ContextKey, int Program), (int VBO, int VAO, int EBO)> dic = null; // (260319Ch) default VAO も context 単位で再利用
                if (o is Sphere s && s.UseDefault)
                    dic = Sphere.DefaultDictionary;
                else if (o is Cylinder c && c.UseDefault)
                    dic = Cylinder.DefaultDictionary;

                if (dic != null && dic.TryGetValue((o.ContextKey, program), out var def))
                    o.Obj = def;//Default形状であれば、VAO, VBO, EBOをセットしておしまい。
                else
                {
                    GenerateSub(o);
                    dic?.Add((o.ContextKey, program), o.Obj); // (260319Ch) 別 context の VAO を誤再利用しない
                }
            }
        }

        void GenerateSub(GLObject o)
        {
            // 260717Cl 変更: VAO を先に bind し、EBO バインドを VAO 状態として記録する (Render 毎の EBO 再バインドを不要にする)。
            // 属性パラメータのタプル配列も毎回確保せず直接呼び出しに展開。
            GL.GenVertexArrays(1, out o.Obj.VAO);
            GL.BindVertexArray(o.Obj.VAO);
            // VBO作成
            GL.GenBuffers(1, out o.Obj.VBO);
            GL.BindBuffer(BufferTarget.ArrayBuffer, o.Obj.VBO);
            //GL.BufferData(BufferTarget.ArrayBuffer, new IntPtr(o.Vertices.Length * Vertex.Stride), o.Vertices, BufferUsageHint.DynamicDraw); // 261111Cl 変更前
            GL.BufferData(BufferTarget.ArrayBuffer, new IntPtr(o.Vertices.Length * Vertex.Stride), o.Vertices, BufferUsageHint.StaticDraw); // 261111Cl 変更: 生成後に書き換えない (BufferSubData/MapBuffer は 4 アプリに無い) ので StaticDraw
            // EBO作成 (VAO bind 中なので VAO に記録される)
            GL.GenBuffers(1, out o.Obj.EBO);
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, o.Obj.EBO);
            //GL.BufferData(BufferTarget.ElementArrayBuffer, new IntPtr(sizeOfUInt * o.Indices.Length), o.Indices, BufferUsageHint.DynamicDraw); // 261111Cl 変更前
            GL.BufferData(BufferTarget.ElementArrayBuffer, new IntPtr(sizeOfUInt * o.Indices.Length), o.Indices, BufferUsageHint.StaticDraw); // 261111Cl 変更: 同上
            //VertexAttribPointerをセット
            // 260718Cl 変更: 5 属性それぞれの「location==-1 なら skip / Enable / *Pointer」定型を 2 つのローカル関数へ集約 (タプル配列は使わずゼロ確保のまま重複を除去)
            EnableIntAttrib(location.ObjType, 0);
            EnableIntAttrib(location.Argb, sizeOfInt);
            EnableFloatAttrib(location.Position, 3, false, sizeOfInt * 2);
            EnableFloatAttrib(location.Normal, 3, true, sizeOfInt * 2 + V3f.SizeInBytes);
            EnableFloatAttrib(location.Uv, 2, false, sizeOfInt * 2 + 2 * V3f.SizeInBytes);
            GL.BindVertexArray(0); // 260717Cl 追加: 後続の ElementArrayBuffer バインドがこの VAO 状態を汚さないよう解除
            return;

            void EnableIntAttrib(int loc, int offset) // core profile では整数属性を IPointer で渡す
            {
                if (loc == -1) return;
                GL.EnableVertexAttribArray(loc);
                GL.VertexAttribIPointer(loc, 1, VertexAttribIntegerType.Int, Vertex.Stride, new IntPtr(offset));
            }
            void EnableFloatAttrib(int loc, int size, bool normalized, int offset)
            {
                if (loc == -1) return;
                GL.EnableVertexAttribArray(loc);
                GL.VertexAttribPointer(loc, size, VertexAttribPointerType.Float, normalized, Vertex.Stride, offset);
            }
        }
    }

    /// <summary>静的メソッド. パラメータのロケーションをセット</summary>
    public static Location GetLocation(int Program)
    {
        var loc = new Location
        {
            
            Argb = GL.GetAttribLocation(Program, "vArgb"),
            Position = GL.GetAttribLocation(Program, "vPosition"),
            Normal = GL.GetAttribLocation(Program, "vNormal"),
            Uv = GL.GetAttribLocation(Program, "vUv"),
            ObjType = GL.GetAttribLocation(Program, "vType"),
            ObjectMatrix = GL.GetUniformLocation(Program, "ObjectMatrix"),
            Texture = GL.GetUniformLocation(Program, "Texture"),
            Emission = GL.GetUniformLocation(Program, "Emission"),
            Ambient = GL.GetUniformLocation(Program, "Ambient"),
            Diffuse = GL.GetUniformLocation(Program, "Diffuse"),
            Specular = GL.GetUniformLocation(Program, "Specular"),
            SpecularPower = GL.GetUniformLocation(Program, "SpecularPower"),
            UseFixedArgb = GL.GetUniformLocation(Program, "UseFixedArgb"),
            IgnoreNormalSides = GL.GetUniformLocation(Program, "IgnoreNormalSides"),
            FixedArgb = GL.GetUniformLocation(Program, "FixedArgb"),
            VertexPathLocation = GL.GetSubroutineUniformLocation(Program, ShaderType.VertexShader, "VertexPath"),
            VertexMeshIndex = GL.GetSubroutineIndex(Program, ShaderType.VertexShader, "renderMeshVertex"),
            VertexTextIndex = GL.GetSubroutineIndex(Program, ShaderType.VertexShader, "renderTextVertex"),
            FragmentPathLocation = GL.GetSubroutineUniformLocation(Program, ShaderType.FragmentShader, "FragmentPath"),
            FragmentSurfaceIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "shadeSurfaceFragment"),
            FragmentTextIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "shadeTextFragment")
        };


        if (GraphicsInfo.All(info => !info.Product.Contains("Parallels")))
        {
            loc.PassPPLL1Index = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passPPLL1"); // (260319Ch) UniformSubroutines 用の正しい index を取得する
            loc.PassPPLL2Index = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passPPLL2");
            loc.PassNormalIndex = GL.GetSubroutineIndex(Program, ShaderType.FragmentShader, "passNormal");
            loc.RenderPass = GL.GetProgramResourceLocation(Program, ProgramInterface.FragmentSubroutineUniform, "RenderPass");
        }

        if (loc.Position == -1)
            throw new Exception("cannot find location!");

        return loc;
    }

    #endregion

    /// <summary>
    /// program番号をセットし、各バッファオブジェクトなどGPUに転送する. 描画前に必ず一度実行する必要がある。
    /// 内部的には、静的メソッド Generate(int program, IEnumerable&lt;GLObject&gt; objects, int contextKey)を呼び出す。 (261230Cl 訂正)
    /// </summary>
    public void Generate(int program, int contextKey = 0) => Generate(program, [this], contextKey); // (260319Ch) 呼び出し元 control の context key を伝搬する

    /// レンダリングを実行. Progaramが正しくセットされていない(Generate()をしていない)場合は例外が発生
    /// </summary>
    private void Render()
    {
        if (Primitives == null)
            return;

        GL.UseProgram(Program);
        var location = Location[(ContextKey, Program)]; // (260319Ch) location cache は current control の context key で引く
        var isText = this is TextObject;
        // (260319Ch) subroutine state は context ごとなので、複数 GLControl では毎回明示する
        if (location.VertexPathLocation != -1)
        {
            var vertexIndex = isText ? location.VertexTextIndex : location.VertexMeshIndex;
            if (vertexIndex != -1)
                GL.UniformSubroutines(ShaderType.VertexShader, 1, ref vertexIndex);
        }

        if (location.RenderPass != -1 && CurrentFragmentRenderPassIndex != -1)
        {
            var renderPassIndex = CurrentFragmentRenderPassIndex;
            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref renderPassIndex); // (260319Ch) PPLL pass1/pass2 は UseProgram 後に設定し直す
        }
        else if (location.FragmentPathLocation != -1 && location.RenderPass == -1)
        {
            var fragmentIndex = isText ? location.FragmentTextIndex : location.FragmentSurfaceIndex;
            if (fragmentIndex != -1)
                GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref fragmentIndex);
        }

        if (this is TextObject text && text.TextureNum != -1)
        {
            GL.ActiveTexture(TextureUnit.Texture0); // (260319Ch) PPLL 合成後でも text sampler が常に unit 0 を向くよう明示する
            GL.Uniform1(location.Texture, 0);
            GL.BindTexture(TextureTarget.Texture2D, text.TextureNum);
            // 260717Cl 変更: TexParameter (Nearest/ClampToBorder) は texture object の状態なので、生成時 (TextObject コンストラクタ) の1回設定へ移動
        }

        if (Mode == DrawingMode.SurfacesAndEdges || Mode == DrawingMode.Edges)
            GL.LineWidth(LineWidth); // (260319Ch) 線幅 state は context ごとなので毎回設定する

        GL.BindVertexArray(Obj.VAO); // 260717Cl 変更: EBO は VAO 状態として Generate 時に記録済みのため、毎描画の再バインドを削除

        int offset = 0;

        foreach (var (t, len) in Primitives)
        {
            // 261230Cl 変更前
            //if ((t == PT.Triangles || t == PT.TriangleStrip || t == PT.TriangleFan)
            //    && (Mode == DrawingMode.Surfaces || Mode == DrawingMode.SurfacesAndEdges || Mode == DrawingMode.Text))
            //    SetMaterialAndDrawElements(location, true, t, len, offset);
            //else
            //{
            //    if ((t == PT.Lines || t == PT.LinesAdjacency || t == PT.LineLoop || t == PT.LineStrip) && (Mode == DrawingMode.Edges || Mode == DrawingMode.SurfacesAndEdges))
            //        SetMaterialAndDrawElements(location, false, t, len, offset);
            //    else if (t == PT.Points && Mode == DrawingMode.Points)
            //        SetMaterialAndDrawElements(location, false, t, len, offset);
            //}
            switch (t) // 261230Cl 変更
            {
                case PT.Triangles or PT.TriangleStrip or PT.TriangleFan when Mode is DrawingMode.Surfaces or DrawingMode.SurfacesAndEdges or DrawingMode.Text:
                    SetMaterialAndDrawElements(location, true, t, len, offset);
                    break;
                case PT.Lines or PT.LinesAdjacency or PT.LineLoop or PT.LineStrip when Mode is DrawingMode.Edges or DrawingMode.SurfacesAndEdges:
                case PT.Points when Mode is DrawingMode.Points:
                    SetMaterialAndDrawElements(location, false, t, len, offset);
                    break;
            }
            offset += len * sizeOfUInt;
        }
    }

    /// <summary>物体の材質と要素をGPUに送信する。Render()関数から呼び出される。</summary>
    /// <param name="location">呼び出し元で取得済みの location cache (260717Cl 追加: primitive 毎の辞書引きを避ける)</param>
    /// <param name="drawSurfaces">Surfaceモードか否か</param>
    // 旧: private void SetMaterialAndDrawElements(bool drawSurfaces, PT mode, int count, int offset) // 260717Cl 変更: location を引数で受ける
    private void SetMaterialAndDrawElements(Location location, bool drawSurfaces, PT mode, int count, int offset)
    {
        var renew = prms.ContextKey != ContextKey || prms.Program != Program;

        if (renew || prms.objmatrix != ObjectMatrix)
            GL.UniformMatrix4(location.ObjectMatrix, false, ref ObjectMatrix);

        (float emi, float amb, float dif, float spe) = drawSurfaces ?
            (Material.Emission, Material.Ambient, Material.Diffuse, Material.Specular) : (0f, 1f, 0f, 0f);

        if (renew || emi != prms.emi)
            GL.Uniform1(location.Emission, emi);

        if (renew || amb != prms.amb)
            GL.Uniform1(location.Ambient, amb);

        if (renew || dif != prms.dif)
            GL.Uniform1(location.Diffuse, dif);

        if (renew || spe != prms.spe)
            GL.Uniform1(location.Specular, spe);

        if (renew || prms.spePow != Material.SpecularPower)
            GL.Uniform1(location.SpecularPower, Material.SpecularPower);

        if (renew || prms.UseFixedArgb != UseFixedArgb)
            GL.Uniform1(location.UseFixedArgb, UseFixedArgb ? 1 : 0);//Trueが1なのはなぜか分からないが、これで動く。

        if (renew || prms.argb != Material.Argb)
            GL.Uniform1(location.FixedArgb, Material.Argb);

        if (renew || prms.ignoreNormal != IgnoreNormalSides)
            GL.Uniform1(location.IgnoreNormalSides, IgnoreNormalSides ? 1 : 0);

        GL.DrawElements(mode, count, DrawElementsType.UnsignedInt, offset);//CullFaceは常に無効

        prms = (ContextKey, Program, emi, amb, dif, spe, Material.SpecularPower, Material.Argb, IgnoreNormalSides, UseFixedArgb, ObjectMatrix); // (260319Ch) uniform cache も context を跨がない
    }
    static private (int ContextKey, int Program, float emi, float amb, float dif, float spe, float spePow, int argb, bool ignoreNormal, bool UseFixedArgb, M4f objmatrix)
         prms = (0, -1, 0, 0, 0, 0, 0, 0, false, false, M4f.Identity); // (260319Ch) 複数 GLControl で uniform cache が干渉しないよう context key を含める


    /// <summary>
    /// レンダリングを実行. Progaramが正しくセットされていない(Generate()をしていない)場合は例外が発生. 
    /// PPLL・DDPモードはDepthTestが無効、ZSORTモードはDepthTestが有効. CullFaceは、クリップ断面のステンシルを作る間を除き常に無効 (261230Cl 訂正)
    /// </summary>
    /// <param name="clip">Clip平面</param>
    public void Render(Clip clip = null)
    {
        if (!Rendered) return;
        GL.UseProgram(Program); // (260319Ch) clip uniform 更新前に現在の object program を明示する
        var activeRenderPassIndex = CurrentFragmentRenderPassIndex; // (260319Ch) clip の stencil/path 切替後も現在の OIT pass を復元できるよう保持する

        // 260717Cl 変更: All / Any / Select+Where の3回列挙を一回のループへ統合 (判定式は従来と同一)
        var allInside = true;   //全てのクリップ面の内側か
        var anyOutside = false; //いずれかのクリップ面の完全外側か
        //List<int> crossingList = null; //外接球と交差するクリップ面の index // 261111Cl 変更前: 毎フレーム List<int> と int[] を確保していた
        // 261111Cl 変更: 外接球と交差するクリップ面の index は span に書く (下の分岐で使うのはクリップ面が 200 枚未満のときだけなので、その範囲はスタック、超えたら配列)
        Span<int> crossing = clip == null ? default : clip.PrmsD.Count < 200 ? stackalloc int[clip.PrmsD.Count] : new int[clip.PrmsD.Count];
        int crossingCount = 0; // 261111Cl 追加
        if (clip != null)
        {
            var prmsD = CollectionsMarshal.AsSpan(clip.PrmsD);
            for (int i = 0; i < prmsD.Length; i++)
            {
                var dot = V4d.Dot(prmsD[i], CircumscribedSphereCenter);
                if (dot - CircumscribedSphereRadius <= 0)
                    allInside = false;
                if (dot + CircumscribedSphereRadius < 0)
                {
                    anyOutside = true;
                    break; //完全外側なら描画しないため、以降の判定は不要
                }
                if (Math.Abs(dot) < CircumscribedSphereRadius)
                    //(crossingList ??= []).Add(i); // 261111Cl 変更前
                    crossing[crossingCount++] = i; // 261111Cl 変更
            }
        }

        //クリップ無効か、有効だが全てのクリップ面の内側にある場合
        if (clip == null || clip.PrmsD.Count == 0 || allInside)
        {
            Render();
        }
        else if (!anyOutside)//クリップ有効でクリップ面を切るようなオブジェクトの場合
        {
            if (clip.PrmsD.Count < 200)//クリップ面が多すぎる場合は計算しない
            {
                //クリップ対象となるクリップ平面
                //int[] indices = crossingList != null ? [.. crossingList] : []; // 261111Cl 変更前
                ReadOnlySpan<int> indices = crossing[..crossingCount]; // 261111Cl 変更: 以下の EnableClips は span 版 (中身・順序は同じ)
                if (!ShowClippedSection)//クリップセクションを表示しない場合
                {
                    clip.EnableClips(Program, indices);//全クリップ有効化 // (260319Ch) mesh/text の各 program に対して clip uniform を設定する
                    Render(); //物体全体の描画
                    Clip.DisableAllClips();//全クリップ無効化
                }
                else///クリップセクションを表示する場合
                {
                    var location = Location[(ContextKey, Program)]; // 260717Cl 追加: ループ内の辞書引きを1回に
                    Span<int> others = stackalloc int[indices.Length]; // 261111Cl 追加: 「i 番目以外」の index の置き場 (ループの外で 1 回だけ確保。indices は 200 未満)
                    Span<int> single = stackalloc int[1]; // 261111Cl 追加: 「i 番目だけ」の置き場
                    GL.Enable(EnableCap.StencilTest);
                    foreach (var i in indices)
                    {
                        DepthTest(false);

                        if (location.PassNormalIndex != -1)//PPLLモードの場合は
                            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref location.PassNormalIndex);//サブルーチンをNormalにする

                        GL.Clear(ClearBufferMask.StencilBufferBit);
                        GL.ColorMask(false, false, false, false); //色は全くかきこまない
                        GL.Enable(EnableCap.CullFace);
                        GL.StencilFunc(StencilFunction.Always, 0, 0);//Stencil Funcを設定 (Always)
                        GL.UseProgram(Program); // (260319Ch) clip.Render() が別 program を使った後でも元へ戻す
                        //clip.EnableClips(Program, [i]);//i番目のクリップのみ有効化 // 261111Cl 変更前
                        single[0] = i; // 261111Cl 変更
                        clip.EnableClips(Program, single);//i番目のクリップのみ有効化 // 261111Cl 変更
                                                      //裏面のみ描画(ステンシル値だけ書き込む)
                        GL.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.IncrWrap);//ステンシル値「+1」
                        GL.CullFace(TriangleFace.Front); //260317Cl CullFaceMode→TriangleFace 表面をカリング
                        
                      
                        Render();
                        //表面のみ描画(→差分をとってマスク画像にする)
                        GL.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.DecrWrap);//ステンシル値「-1」
                        GL.CullFace(TriangleFace.Back);//260317Cl CullFaceMode→TriangleFace 裏面をカリング
                        Render();
                        //ここまででステンシル完成(0以外が有効)

                        //ここからクリップ平面を描画
                        if (activeRenderPassIndex != -1)
                            GL.UniformSubroutines(ShaderType.FragmentShader, 1, ref activeRenderPassIndex); // (260319Ch) PPLL だけでなく DDP でも clip plane を現在の render pass へ戻す

                        GL.ColorMask(true, true, true, true);
                        GL.StencilFunc(StencilFunction.Notequal, 0, ~0); //ステンシル値が0でない部分が描画(切断面の描画). ~0 は補数(11111111)
                        GL.Disable(EnableCap.CullFace);
                        GL.UseProgram(Program); // (260319Ch) clip plane 描画後に対象 object の program へ戻す
                        //clip.EnableClips(Program, indices.Where(j => j != i));//i番目のクリップ以外を有効化 // 261111Cl 変更前: 毎回 Where と ToArray で配列を作っていた
                        int othersCount = 0; // 261111Cl 変更: 順序はそのまま i 以外を詰める
                        foreach (var j in indices)
                            if (j != i) others[othersCount++] = j;
                        clip.EnableClips(Program, others[..othersCount]);//i番目のクリップ以外を有効化 // 261111Cl 変更
                        DepthTest(CurrentDepthTestEnabled); // (260319Ch) ZSORT / PPLL / DDP すべてで現在の phase の depth state をそのまま復元する
                        if (!CurrentDepthWriteEnabled) GL.DepthMask(false); // 261231Cl 追加
                        clip.Render(i, Material);//i番目のクリップ面を描画
                    }
                    GL.Disable(EnableCap.StencilTest);
                    GL.UseProgram(Program); // (260319Ch) 最後の本体描画前に program を戻す
                    clip.EnableClips(Program, indices);//全クリップ有効化
                    Render(); //物体全体の描画
                    Clip.DisableAllClips();//全クリップ無効化
                }
            }
        }
    }

    internal static readonly V3d vZ = new(0, 0, 1);

    public static void DepthTest(bool flag)
    {
        GLable(flag, EnableCap.DepthTest);
        GL.DepthMask(flag);
    }

    public static void GLable(bool flag, EnableCap cap)
    {
        if (flag) GL.Enable(cap);
        else GL.Disable(cap);
    }
}
#endregion

#region クリップ
/// <summary>描画範囲をクリップ(切り取る)する.</summary>
public class Clip
{
    /// <summary>同時に有効化できるクリップ面の上限. シェーダ側 (vert.c / fragZSORT.c 等) の ClipPlanes[8] と一致させる. 260717Cl 追加</summary>
    public const int MaxClipPlanes = 8;

    private readonly List<Quads> Planes = [];
    private readonly List<float> PrmsF = [];
    public List<V4d> PrmsD = [];
    private int Program = 0;
    private readonly Dictionary<int, (int ClipPlanesLocation, int ClipNumLocation)> ProgramLocations = []; // (260319Ch) mesh/text で uniform location を分けて保持する

    public Clip(params V4d[] planeParams)
    {
        for (int i = 0; i < planeParams.Length; i++)
        {
            var prms = planeParams[i] / new V3d(planeParams[i]).Length;
            var norm = new V3d(prms);
            var rot = GLGeometry.CreateRotationFromZ(norm);

            var pts = new[] { new V3d(100, 0, 0), new V3d(0, 100, 0), new V3d(-100, 0, 0), new V3d(0, -100, 0) };
            for (int j = 0; j < pts.Length; j++)
                pts[j] = rot * pts[j] - norm * prms.W * 1.0005;

            var obj = new Quads(pts[0], pts[1], pts[2], pts[3], new Material(0), DrawingMode.Surfaces)
            {
                UseFixedArgb = true,
                IgnoreNormalSides = false,
                //Primitives = [(PT.TriangleFan, 0)] // 261216Cl 変更前: 要素数 0 で上書きしていたため、切り口のふた (断面) が描かれていなかった
            };
            obj.Primitives = [obj.Primitives[0]]; // 261216Cl 変更: 面の扇だけを、Polygon が数えた要素数のまま残す (辺と点は描かない)
            Planes.Add(obj);
            PrmsF.AddRange(prms.ToArrayF());
            PrmsD.Add(prms);
        }
    }

    //public void Generate(int program, bool generateRenderPlanes = true) // 261216Cl 変更前
    /// <param name="contextKey">261216Cl 追加: 呼び出し元の <see cref="GLControlAlpha.CacheKey"/>。断面の面の Location の登録と VAO をその context の物として扱う (G01)</param>
    public void Generate(int program, bool generateRenderPlanes = true, int contextKey = 0)
    {
        if (generateRenderPlanes)
        {
            Program = program;
            //Planes.ForEach(p => p.Generate(program)); // 261216Cl 変更前: context key 0 で Location を登録していたので、program の番号が同じ別の窓の Location を引き得た (G01)
            Planes.ForEach(p => p.Generate(program, contextKey)); // 261216Cl 変更
        }

        ProgramLocations[program] = (GL.GetUniformLocation(program, "ClipPlanes"), GL.GetUniformLocation(program, "ClipNum"));
    }

    /// <summary>261216Cl 追加: 断面の面の VAO・VBO・EBO を消す (G03)。面を作った context を current にしてから呼ぶ。
    /// 従来は <see cref="GLControlAlpha.SetClip"/> のたびに新しい面を作るだけで古い面を消さず、面 1 枚ごとに VAO 1 個と buffer 2 個が漏れていた。
    /// <see cref="GLObject.Dispose"/> は使わない (Sphere・Cylinder の既定の VAO の登録まで消すため)。</summary>
    /// <param name="contextKey">いま current の context の <see cref="GLControlAlpha.CacheKey"/>。別の context で作った面は消さない (同じ番号の別の物を消してしまうため)</param>
    internal void ReleasePlanes(int contextKey)
    {
        foreach (var p in Planes)
        {
            if (p.Obj is (0, 0, 0)) // まだ作っていない・消した面
                continue;
            Debug.Assert(p.ContextKey == contextKey, "Clip の面は、作った context でだけ消す");
            if (p.ContextKey != contextKey)
                continue;
            if (p.Obj.VAO != 0) GL.DeleteVertexArray(p.Obj.VAO);
            if (p.Obj.VBO != 0) GL.DeleteBuffer(p.Obj.VBO);
            if (p.Obj.EBO != 0) GL.DeleteBuffer(p.Obj.EBO);
            p.Obj = default;
        }
    }

    public void Render(int index, Material mat)
    {
        Planes[index].Material = mat;
        Planes[index].Render();
    }

    public void EnableClips(int program, IEnumerable<int> indices)
    {
        if (!ProgramLocations.ContainsKey(program)) // 261111Cl 変更: 従来どおり、program が未登録なら indices を読まずに戻る
            return;
        EnableClips(program, (ReadOnlySpan<int>)(indices as int[] ?? indices.ToArray())); // 261111Cl 変更: 本体は span 版 (下) へ。処理は従来と同じ
    }

    /// <summary>261111Cl 追加: <see cref="EnableClips(int, IEnumerable{int})"/> の span 版。描画のたびに配列を作らずに済む。処理は従来の IEnumerable 版と同じ。</summary>
    public void EnableClips(int program, ReadOnlySpan<int> indices)
    {
        if (!ProgramLocations.TryGetValue(program, out var locations))
            return;

        //var enabledIndices = indices as int[] ?? indices.ToArray(); // (260319Ch) Count/Contains の多重列挙を避ける // 261111Cl 変更前 (旧 IEnumerable 版の本体)
        var enabledIndices = indices; // 261111Cl
        // 260717Cl 変更: シェーダ側 ClipPlanes[MaxClipPlanes] を超える面数は GLSL 配列外読みや ClipDistance の不正 enum になるため上限で打ち切る
        // (従来は 9 面以上同時交差で未定義動作だった。打ち切り時は先頭 MaxClipPlanes 面のみ適用となり正確な描画は保証されない)
        Debug.Assert(enabledIndices.Length <= MaxClipPlanes, $"同時に有効化できるクリップ面は {MaxClipPlanes} 枚まで (要求: {enabledIndices.Length})");
        int count = Math.Min(enabledIndices.Length, MaxClipPlanes);
        GL.Uniform1(locations.ClipNumLocation, count);

        for (int i = 0; i < count; i++)
            GL.Enable(EnableCap.ClipDistance0 + i);
        for (int i = count; i < MaxClipPlanes; i++)
            GL.Disable(EnableCap.ClipDistance0 + i);

        if (count > 0)
        {
            var prmsSpan = CollectionsMarshal.AsSpan(PrmsF);
            Span<float> clipPlanes = stackalloc float[MaxClipPlanes * 4]; // 260717Cl 変更: 上限が小さい定数なので ArrayPool より stackalloc が簡潔かつ高速
            for (int i = 0; i < count; i++)
                prmsSpan.Slice(enabledIndices[i] * 4, 4).CopyTo(clipPlanes.Slice(i * 4, 4));
            GL.Uniform4(locations.ClipPlanesLocation, count, ref clipPlanes[0]);
        }
    }
    public static void DisableAllClips()
    {
        for (int i = 0; i < MaxClipPlanes; i++)
            GL.Disable(EnableCap.ClipDistance0 + i);
    }
}
#endregion

#region 線分
public class Lines : GLObject
{
    public Lines(V3d[] vertices, float lineWidth, Material mat) : base(mat, DrawingMode.Edges)
    {
        ShowClippedSection = false;//クリップ断面は表示しない
        IgnoreNormalSides = true;//裏表を無視する
        LineWidth = lineWidth;
        var center = TkEx.Average(vertices);
        CircumscribedSphereCenter = new V4d(center, 1);
        CircumscribedSphereRadius = Math.Sqrt(vertices.Max(v => (v - center).LengthSquared)); // 260717Cl 変更: 要素毎の sqrt を最後の1回に (sqrt は単調なので結果は同一)
        Vertices = new Vertex[vertices.Length]; // 260717Cl 変更: LINQ の中間確保をやめ直接書き込み
        Indices = new uint[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            Vertices[i] = new Vertex(vertices[i].ToV3f(), mat.Argb);
            Indices[i] = (uint)i;
        }
        Primitives = [(PT.LineStrip, vertices.Length)];
    }
}

#endregion

#region 三角形、四角形、円板、多角形
/// <summary>多角形 (凸多角形) 点集合が完全に平面に乗らない場合でも、最小二乗法で法線を求める</summary>
public class Polygon : GLObject
{
    public Polygon(Material mat, DrawingMode mode) : base(mat, mode) { }

    public Polygon(Vector3DBase[] vertices, Material mat, DrawingMode mode)
        : this(vertices.Select(v => new V3d(v.X, v.Y, v.Z)).ToArray(), mat, mode) { }

    public Polygon(Material mat, DrawingMode mode, params V3d[] vertices) : this(vertices, mat, mode) { } // 260717Cl 変更: params 配列は呼び出し毎に新規なので複製不要

    //260317Cl 変更: vertices.Count()の繰り返し呼出しを回避するためToArray具体化
    public Polygon(IEnumerable<V3d> vertices, Material mat, DrawingMode mode) : base(mat, mode)
    {
        ShowClippedSection = false;//クリップ断面は表示しない
        IgnoreNormalSides = true;//裏表を無視する

        var vecs = vertices as V3d[] ?? vertices.ToArray();
        if (vecs.Length == 3)//三角形の場合は特別処理
        {
            var center = (vecs[0] + vecs[1] + vecs[2]) / 3;
            CircumscribedSphereCenter = new V4d(center, 1);
            CircumscribedSphereRadius = Math.Sqrt(vecs.Max(v => (v - center).LengthSquared)); // 260717Cl 変更: sqrt を1回に
            var normF = V3d.Cross(vecs[0] - vecs[1], vecs[1] - vecs[2]).ToV3f();
            Vertices = [new Vertex(vecs[0].ToV3f(), normF, mat.Argb), new Vertex(vecs[1].ToV3f(), normF, mat.Argb), new Vertex(vecs[2].ToV3f(), normF, mat.Argb)]; // 260717Cl 変更: LINQ を展開
            Indices = [0, 1, 2, 0, 1, 2, 0, 1, 2];
            // 261230Cl 変更前
            //Primitives = new (PT Type, int Count)[3];
            //Primitives[0] = (PT.Triangles, 3);//surfaces
            //Primitives[1] = (PT.LineLoop, 3);//edges
            //Primitives[2] = (PT.Points, 3);//points
            Primitives = [(PT.Triangles, 3), (PT.LineLoop, 3), (PT.Points, 3)]; //surfaces, edges, points // 261230Cl 変更
        }
        else
        {
            var center = TkEx.Average(vecs);
            CircumscribedSphereCenter = new V4d(center, 1);
            CircumscribedSphereRadius = Math.Sqrt(vecs.Max(v => (v - center).LengthSquared)); // 260717Cl 変更: sqrt を1回に
            var polygonInfo = GLGeometry.PolygonInfo(vecs, V3d.Zero);
            var normF = polygonInfo.Norm.ToV3f();
            var centerF = polygonInfo.Center.ToV3f();
            var indicesList = polygonInfo.Indices;
            indicesList.Insert(0, (uint)vecs.Length);
            var indicesArray = indicesList.ToArray();

            //最終処理
            Vertices = new Vertex[vecs.Length + 1];
            for (int i = 0; i < vecs.Length; i++) // 260717Cl 変更: 中間配列を作らず直接書き込み
                Vertices[i] = new Vertex(vecs[i].ToV3f(), normF, mat.Argb);
            Vertices[^1] = new Vertex(centerF, normF, mat.Argb);

            // 261230Cl 変更前
            //Indices = new uint[indicesArray.Length * 3 - 4];
            //Primitives = new (PT Type, int Count)[3];
            ////surfaces
            //indicesArray.AsSpan().CopyTo(Indices.AsSpan(0, indicesArray.Length));
            //Primitives[0] = (PT.TriangleFan, indicesList.Count);
            ////edges
            //indicesArray.AsSpan(2).CopyTo(Indices.AsSpan(indicesArray.Length, indicesArray.Length - 2));
            //Primitives[1] = (PT.LineLoop, indicesList.Count - 2);
            ////points
            //indicesArray.AsSpan(2).CopyTo(Indices.AsSpan(indicesArray.Length * 2 - 2, indicesArray.Length - 2));
            //Primitives[2] = (PT.Points, indicesList.Count - 2);
            var ring = indicesArray.AsSpan(2); // 261230Cl 変更: 先頭の 2 つ (中心と、始点の 1 回目) を除いた、頂点の一周
            Indices = [.. indicesArray, .. ring, .. ring]; //surfaces, edges, points
            Primitives = [(PT.TriangleFan, indicesArray.Length), (PT.LineLoop, ring.Length), (PT.Points, ring.Length)];
        }
    }
    /// <summary>多角形を分解する (Quadsにして返す)</summary>
    public Polygon[] Decompose(int order = 1)
    {
        V3d[] inputs;
        if (Primitives[0].Type == PT.Triangles)
            inputs = [.. Vertices.Select(v => v.Position.ToV3d())];
        else
        {
            inputs = new V3d[Primitives[0].Count - 2];
            for (int i = 1, n = 0; i < Primitives[0].Count - 1; i++, n++)
                inputs[n] = Vertices[Indices[i]].Position.ToV3d();
        }

        var outputs = decompose(inputs, order); // 260717Cl 変更: 不要な配列複製 [.. inputs] を除去 (decompose は入力を変更しない)

        var results = new Polygon[outputs.Length];
        for (int i = 0; i < results.Length; i++)
        {
            var output = outputs[i];
            var vList = new Vertex[output.Length]; // 260717Cl 変更: LINQ の中間確保をやめ直接書き込み
            var iList = new uint[output.Length];
            for (int j = 0; j < output.Length; j++)
            {
                vList[j] = new Vertex(output[j].ToV3f(), Vertices[0].Normal, Vertices[0].Argb);
                iList[j] = (uint)j;
            }

            var center = TkEx.Average(output);
            results[i] = new Polygon(Material, Mode)
            {
                ShowClippedSection = false,//クリップ断面は表示しない
                IgnoreNormalSides = true,//裏表を無視する
                Vertices = vList,
                Indices = iList,
                Primitives = [(PT.Triangles, iList.Length)],
                CircumscribedSphereCenter = new V4d(center, 1),
                CircumscribedSphereRadius = Math.Sqrt(output.Max(v => (v - center).LengthSquared)), // 260717Cl 変更: sqrt を1回に
                Tag = Tag,
                Rendered = Rendered,
            };
        }
        return results;
    }


    /// <summary>Decomposeから呼びばれる再帰的関数</summary>
    static V3d[][] decompose(V3d[] srcVertex, int ord)
    {
        if (ord == 0)//ゼロの場合、これ以上分解しない
            return [srcVertex];

        //頂点と、頂点間の中点を、交互に追加. 260717Cl 変更: サイズ確定のため List → 配列
        var newVertices = new V3d[srcVertex.Length * 2];
        newVertices[0] = (srcVertex[^1] + srcVertex[0]) / 2;
        newVertices[1] = srcVertex[0];
        for (int i = 1; i < srcVertex.Length; i++)
        {
            newVertices[i * 2] = (srcVertex[i - 1] + srcVertex[i]) / 2;
            newVertices[i * 2 + 1] = srcVertex[i];
        }

        var center = TkEx.Average(srcVertex);

        //中心と新しい頂点を組み合わせて、3角形を作り、再帰的に分割する
        var resultVertices = new V3d[newVertices.Length][];
        for (int i = 0; i < newVertices.Length; i++)
        {
            var j = i < newVertices.Length - 1 ? i + 1 : 0;
            resultVertices[i] = [center, newVertices[i], newVertices[j]];
        }
        return [.. resultVertices.SelectMany(v => decompose(v, ord - 1))];
    }
}

/// <summary>三角形</summary>
public class Triangle(V3d a, V3d b, V3d c, Material mat, DrawingMode mode) : Polygon([a, b, c], mat, mode)
{
    public Triangle(Vector3DBase a, Vector3DBase b, Vector3DBase c, Material mat, DrawingMode mode)
   : this(new V3d(a.X, a.Y, a.Z), new V3d(b.X, b.Y, b.Z), new V3d(c.X, c.Y, c.Z), mat, mode) { }
}

/// <summary>四角形</summary>
public class Quads : Polygon
{
    public Quads(Vector3DBase a, Vector3DBase b, Vector3DBase c, Vector3DBase d, Material mat, DrawingMode mode)
    : this(new V3d(a.X, a.Y, a.Z), new V3d(b.X, b.Y, b.Z), new V3d(c.X, c.Y, c.Z), new V3d(d.X, d.Y, d.Z), mat, mode) { }

    public Quads(V3d a, V3d b, V3d c, V3d d, Material mat, DrawingMode mode)
        : base([a, b, c, d], mat, mode) { }

    public Quads(V3d[] vertices, Material mat, DrawingMode mode)
        : base(vertices, mat, mode) { }
}

/// <summary>円 (ディスク)</summary>
public class Disk(V3d origin, V3d normal, double radius, Material mat, DrawingMode mode, int slices = 60)
    : Polygon(CreateCircleVertices(origin, normal, radius, slices), mat, mode)
{
    public Disk(Vector3DBase origin, Vector3DBase normal, double radius, Material mat, DrawingMode mode, int slices = 60)
        : this(new V3d(origin.X, origin.Y, origin.Z), new V3d(normal.X, normal.Y, normal.Z), radius, mat, mode, slices) { }

    public Disk(V3d origin, V3d normal, double radius, float lineWidth, Material mat, DrawingMode mode, int slices = 60)
        : this(origin, normal, radius, mat, mode, slices)
    { LineWidth = lineWidth; }

    /// <summary>260717Cl 追加: 円周頂点の生成。回転行列を頂点毎ではなく1回だけ計算する</summary>
    private static V3d[] CreateCircleVertices(in V3d origin, in V3d normal, double radius, int slices)
    {
        var rot = GLGeometry.CreateRotationFromZ(normal); // 260718Cl 変更: Pipe/Clip と同じ helper に集約 (vZ=(0,0,1) なので軸・角は従来と同一。CreateFromAxisAngle は軸を内部正規化し CalculateAngle はスケール不変。normal≈-Z の退化ケースも helper 側で正しく処理される)
        var vertices = new V3d[slices];
        for (int i = 0; i < slices; i++)
        {
            var (sin, cos) = Math.SinCos((double)i / slices * 2 * Math.PI);
            var p = radius * new V2d(sin, cos);
            vertices[i] = new V3d(
                rot.M11 * p.X + rot.M12 * p.Y + origin.X,
                rot.M21 * p.X + rot.M22 * p.Y + origin.Y,
                rot.M31 * p.X + rot.M32 * p.Y + origin.Z);
        }
        return vertices;
    }
}

/// <summary>穴あきディスク</summary>
public class HoledDisk : GLObject
{
    public double RadiusInner, RadiusOuter;

    public V3d Origin, Normal;
    public HoledDisk(V3d origin, V3d normal, double radius1, double radius2, Material mat, DrawingMode mode, int slices = 60):base(mat,mode)
    {
        RadiusInner=Math.Min(radius1, radius2);
        RadiusOuter=Math.Max(radius1, radius2);
        Origin = origin;
        Normal = normal;

        CircumscribedSphereCenter = new V4d(origin, 1);
        CircumscribedSphereRadius = RadiusOuter;

        // var t = ValueEnumerable.Range(0, slices).Select(i => Math.SinCos((double)i / slices * 2 * Math.PI)).ToArray(); // 261111Cl 変更前
        var t = Enumerable.Range(0, slices).Select(i => Math.SinCos((double)i / slices * 2 * Math.PI)).ToArray(); // 261111Cl 変更: ZLinq を外したので標準 LINQ

        IgnoreNormalSides = true;

        var rotMat = GLGeometry.CreateRotationFromZ(normal); // 260718Cl 変更: Disk と同様に helper へ集約 (従来と軸・角は同一)

        var vertices = new V3d[slices * 2];

        for (int i = 0; i < slices; i++)
        {
            vertices[i] = new V3d(RadiusOuter * t[i].Sin, RadiusOuter * t[i].Cos, 0);
            vertices[i + slices] = new V3d(RadiusInner * t[i].Sin, RadiusInner * t[i].Cos, 0);
        }

        // 260717Cl 変更: List+AddRange の多段結合を、サイズ確定済み配列への直接書き込みへ (並びは従来と同一)
        var triCount = slices * 6;
        Indices = new uint[triCount * 2 + vertices.Length];
        for (int i = 0, n = 0; i < slices; i++)
        {
            uint i0 = (uint)i;
            uint i1 = i < slices - 1 ? (uint)(i + 1) : 0u;
            //uint i2 = (uint)(i < slices - 1 ? i + slices + 1 : slices + 1); // 261231Cl 変更前
            uint i2 = (uint)(i < slices - 1 ? i + slices + 1 : slices); // 261231Cl 変更: 最後の四角形は、内側の円の最初の点へ戻る
            uint i3 = (uint)(i + slices);
            Indices[n++] = i0; Indices[n++] = i1; Indices[n++] = i2;
            Indices[n++] = i0; Indices[n++] = i2; Indices[n++] = i3;
        }
        Array.Copy(Indices, 0, Indices, triCount, triCount); //LineLoop も同じ並びを使う
        for (int i = 0; i < vertices.Length; i++)
            Indices[triCount * 2 + i] = (uint)i; //Points

        Primitives = [(PT.Triangles, triCount), (PT.LineLoop, triCount), (PT.Points, vertices.Length)];

        Vertices = new Vertex[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
            Vertices[i] = new Vertex((rotMat * vertices[i] + origin).ToV3f(), normal.ToV3f(), mat.Argb);
    }

    public HoledDisk(Vector3DBase origin, Vector3DBase normal, double radius1, double radius2, Material mat, DrawingMode mode, int slices = 60)
        : this(new V3d(origin.X, origin.Y, origin.Z), new V3d(normal.X, normal.Y, normal.Z), radius1, radius2, mat, mode, slices) { }

    public HoledDisk(V3d origin, V3d normal, double radius1, double radius2, float lineWidth, Material mat, DrawingMode mode, int slices = 60)
        : this(origin, normal, radius1, radius2, mat, mode, slices)
    { LineWidth = lineWidth; }
}

#endregion

#region 多面体、立方体
/// <summary>多面体 (凸多面体)</summary>
public class Polyhedron : GLObject
{
    public Polyhedron(IEnumerable<Vector3DBase> vertices, Material mat, DrawingMode mode)
        : this(vertices.Select(v => new V3d(v.X, v.Y, v.Z)), mat, mode) { }

    public Polyhedron(IEnumerable<V3d> vertices, Material mat, DrawingMode mode) : base(mat, mode)
    {
        var vrs = vertices as V3d[] ?? vertices.ToArray(); // 260717Cl 変更: IEnumerable の多重列挙 (Average/Max/ToArray) を避けるため最初に一度だけ配列化
        var center = TkEx.Average(vrs);
        CircumscribedSphereCenter = new V4d(center, 1);
        CircumscribedSphereRadius = Math.Sqrt(vrs.Max(v => (v - center).LengthSquared)); // 260717Cl 変更: sqrt を1回に

        //任意の三点を選び、平面方程式を作り、それらが最も端面であるかを評価し、端面である場合はリストに加える
        var candidates = new List<V3d[]>();

        for (int i = 0; i < vrs.Length - 2; i++)
            for (int j = i + 1; j < vrs.Length - 1; j++)
                for (int k = j + 1; k < vrs.Length; k++)
                {
                    V3d A = vrs[i], B = vrs[j], C = vrs[k];
                    var V = V3d.Cross(C - A, A - B);
                    if (V.LengthSquared <= 1E-8 * (C - A).LengthSquared * (A - B).LengthSquared) continue; // 261231Cl 追加: 一直線に並ぶ 3 点は平面を決めない (全頂点を含む 1 枚の面に潰れていた)

                    // 260717Cl 変更: 2回の All 走査を1回のループに統合 (判定式・閾値は従来と同一)
                    bool anyPositive = false, anyNegative = false; //平面の両側に頂点があるか
                    foreach (var v in vrs)
                    {
                        var dot = V3d.Dot(v - A, V);
                        if (dot >= 0.0000001) anyPositive = true;
                        if (dot <= -0.0000001) anyNegative = true;
                        if (anyPositive && anyNegative) break; //両側にあれば端面ではない
                    }

                    if (!anyPositive || !anyNegative)
                        if (candidates.All(cand => !(cand.Contains(A) && cand.Contains(B) && cand.Contains(C))))
                            candidates.Add([.. vrs.Where(v => Math.Abs(V3d.Dot(v - A, V)) < 0.0000001)]);
                }

        //各面を構成する頂点集合に対して
        var vList = new List<Vertex>();
        var iList2 = new List<List<uint>>();
        var types = new List<PT>();
        var offset = (uint)0;
        foreach (var cand in CollectionsMarshal.AsSpan(candidates))
        {
            if (cand.Length == 3)
            {
                var norm = V3d.Cross(cand[0] - cand[1], cand[2] - cand[1]).ToV3f();
                foreach (var p in cand) // 260717Cl 変更: Select の遅延列挙をやめ直接追加
                    vList.Add(new Vertex(p.ToV3f(), norm, mat.Argb));//多面体頂点を追加

                for(int i = 0;i<3; i++)
                    iList2.Add([offset + 0, offset + 1, offset + 2]);
                types.AddRange([PT.Triangles, PT.LineLoop, PT.Points]);
                offset += 3;
            }
            else
            {
                var polygonInfo = GLGeometry.PolygonInfo(cand, center);

                var normF = polygonInfo.Norm.ToV3f(); // 260717Cl 追加: 頂点毎の再変換を避ける
                foreach (var p in cand)
                    vList.Add(new Vertex(p.ToV3f(), normF, mat.Argb));//多面体頂点を追加
                vList.Add(new Vertex(polygonInfo.Center.ToV3f(), normF, mat.Argb));//面の中心を追加 (261230Cl 訂正)

                // 261230Cl 変更前
                //var iTemp = new List<uint>([(uint)(vList.Count - 1)]);//多面体中心のインデックスを追加
                //var offsetIndices = polygonInfo.Indices.Select(n => n + offset).ToList();
                //iTemp.AddRange(offsetIndices);//多面体頂点のインデックスを追加
                //
                //iList2.Add(iTemp);
                //types.Add(PT.TriangleFan);
                //
                //offsetIndices.RemoveAt(0);
                //iList2.Add(offsetIndices);
                //iList2.Add(offsetIndices);
                //types.Add(PT.LineLoop);
                //types.Add(PT.Points);
                var offsetIndices = polygonInfo.Indices.Select(n => n + offset).ToList(); // 261230Cl 変更
                iList2.Add([(uint)(vList.Count - 1), .. offsetIndices]); //TriangleFan: 面の中心と、始点に戻る頂点の列
                offsetIndices.RemoveAt(0);
                iList2.AddRange([offsetIndices, offsetIndices]); //LineLoop, Points
                types.AddRange([PT.TriangleFan, PT.LineLoop, PT.Points]);

                offset += (uint)(cand.Length + 1);
            }
        }
        IgnoreNormalSides = true;

        Vertices = [.. vList];
        Indices = [.. iList2.SelectMany(i => i)];

        Primitives = [.. types.Select((t, i) => (t, iList2[i].Count))];
    }

    /// <summary>
    /// PolyhedronをPolygonに分解する.
    /// orderを指定すると、分解したPolygonをさらに分割する.
    /// </summary>
    public Polygon[] ToPolygons(int order = 0)
    {
        var p = new Polygon[Primitives.Length / 3];

        for (int i = 0, offsetIndices = 0, offsetVertices = 0; i < p.Length; i++)
        {
            p[i] = new Polygon(Material, Mode) { Primitives = [Primitives[i * 3], Primitives[i * 3 + 1], Primitives[i * 3 + 2]] };

            p[i].Indices = new uint[p[i].Primitives.Sum(o => o.Count)];

            Array.Copy(Indices, offsetIndices, p[i].Indices, 0, p[i].Indices.Length);

            for (int j = 0; j < p[i].Indices.Length; j++) // 260717Cl 変更: Select による配列再確保をやめ in-place でシフト
                p[i].Indices[j] -= (uint)offsetVertices;
            offsetIndices += p[i].Indices.Length;

            p[i].Vertices = new Vertex[p[i].Indices.Distinct().Count()];
            Array.Copy(Vertices, offsetVertices, p[i].Vertices, 0, p[i].Vertices.Length);
            offsetVertices += p[i].Vertices.Length;

            var center = TkEx.Average(p[i].Vertices.Select(e => e.Position));
            p[i].CircumscribedSphereCenter = new V4d(center, 1);
            p[i].CircumscribedSphereRadius = MathF.Sqrt(p[i].Vertices.Max(v => (v.Position - center).LengthSquared)); // 260717Cl 変更: sqrt を1回に (V3f.Length と同じ MathF.Sqrt で従来とビット一致)
            p[i].Rendered = Rendered;
            p[i].IgnoreNormalSides = true;
            p[i].ShowClippedSection = false;
            p[i].Tag = Tag;
        }
        // 261230Cl 変更前
        //if (order == 0)
        //    return p;
        //else
        //{
        //    var polygons = p.SelectMany(o => o.Decompose(order)).ToArray();
        //    return polygons;
        //}
        return order == 0 ? p : [.. p.SelectMany(o => o.Decompose(order))]; // 261230Cl 変更
    }
}

/// <summary>平行六面体(原点と3辺のベクトルで定義)</summary>
public class Parallelepiped(V3d o, V3d a, V3d b, V3d c, Material mat, DrawingMode mode)
    : Polyhedron([o, o + a, o + b, o + c, o + a + b, o + b + c, o + c + a, o + a + b + c], mat, mode)
{
}

#endregion

#region 球体 楕円球、真球
/// <summary>楕円球 (原点と3方向のベクトルで定義される).  6*(2*slices+1)^2 の頂点が生成される</summary>
public class Ellipsoid : GLObject
{
    public static int DefaultSlices = 2;

    public V3d Origin { get; set; }
    public V3d RadiusVector1 { get; set; }
    public V3d RadiusVector2 { get; set; }
    public V3d RadiusVector3 { get; set; }

    public Ellipsoid(Vector3DBase o, Vector3DBase a, Vector3DBase b, Vector3DBase c, Material mat, DrawingMode mode, int slices = 0)
    : this(new V3d(o.X, o.Y, o.Z), new V3d(a.X, a.Y, a.Z), new V3d(b.X, b.Y, b.Z), new V3d(c.X, c.Y, c.Z), mat, mode, slices) { }

    /// <summary>楕円球 (中心位置と3方向のベクトルで定義される).  6*(2*slices+1)^2 の頂点が生成される</summary>
    /// <param name="o">中心位置</param>
    /// <param name="v1">中心位置からのベクトル1</param>
    /// <param name="v2">中心位置からのベクトル2</param>
    /// <param name="v3">中心位置からのベクトル3</param>
    /// <param name="mat">素材</param>
    /// <param name="mode">描画モード</param>
    /// <param name="slices">分割数. 6*(2*slices+1)^2 の頂点が生成される. </param>
    public Ellipsoid(in V3d o, in V3d v1, in V3d v2, in V3d v3, Material mat, DrawingMode mode, int slices = 0) : base(mat, mode)
    {
        Origin = o;
        RadiusVector1 = v1;
        RadiusVector2 = v2;
        RadiusVector3 = v3;

        CircumscribedSphereCenter = new V4d(o, 1);
        CircumscribedSphereRadius = new[] { v1.Length, v2.Length, v3.Length }.Max();

        if (slices == 0)
        {
            if (v1.LengthSquared == v2.LengthSquared && v2.LengthSquared == v3.LengthSquared)
            {
                if (Sphere.DefaultIndices != null)
                {
                    Vertices = Sphere.DefaultVertices;
                    Indices = Sphere.DefaultIndices;
                    Primitives = Sphere.DefaultPrimitives;
                    ObjectMatrix = new M4d(new V4d(v1, 0), new V4d(v2, 0), new V4d(v3, 0), new V4d(o, 1)).ToM4f();
                    return;
                }
                else
                    slices = Sphere.DefaultSlices;
            }
            else
                slices = DefaultSlices;
        }

        var transMat = new M4d { Column0 = new V4d(v1, 0), Column1 = new V4d(v2, 0), Column2 = new V4d(v3, 0), Column3 = new V4d(o, 1) };

        //さいころの6面方向
        M3d[] rot = [
                new M3d(1, 0, 0, 0, 1, 0, 0, 0, 1),
                new M3d(1, 0, 0, 0, 0, -1, 0, 1, 0),
                new M3d(1, 0, 0, 0, -1, 0, 0, 0, -1),
                new M3d(1, 0, 0, 0, 0, 1, 0, -1, 0),
                new M3d(0, 0, 1, 0, 1, 0, -1, 0, 0),
                new M3d(0, 0, -1, 0, 1, 0, 1, 0, 0), ];

        Vertices = new Vertex[rot.Length * (slices * 2 + 1) * (slices * 2 + 1)];
        for (int i = 0, j = 0; i < rot.Length; i++)
            for (int h = -slices; h <= slices; h++)
                for (int w = -slices; w <= slices; w++)
                {
                    var n = new V4d(V3d.Normalize(rot[i] * new V3d(w, h, slices)), 1);
                    var v = transMat * n;
                    Vertices[j++] = new Vertex(v.ToV3f(), n.ToV3f(), mat.Argb);
                }

        // 260717Cl 変更: List+AddRange の多段結合を、サイズ確定済み配列への直接書き込みへ (並びは従来と同一: Points → Triangles → Lines)
        var side = 2 * slices;
        var pointCount = Vertices.Length;
        var surfaceCount = rot.Length * side * side * 6;
        var edgeCount = rot.Length * (side * side * 4 + side * 4);
        Indices = new uint[pointCount + surfaceCount + edgeCount];
        for (int i = 0; i < pointCount; i++)
            Indices[i] = (uint)i;
        int ns = pointCount, ne = pointCount + surfaceCount;
        for (int i = 0; i < rot.Length; i++)
            for (int h = 0; h < side; h++)
                for (int w = 0; w < side; w++)
                {
                    var current = (uint)(i * (side + 1) * (side + 1) + h * (side + 1) + w);
                    uint right = current + 1, below = current + (uint)side + 1, belowRight = current + (uint)side + 2;
                    Indices[ns++] = current; Indices[ns++] = right; Indices[ns++] = belowRight;
                    Indices[ns++] = current; Indices[ns++] = belowRight; Indices[ns++] = below;

                    Indices[ne++] = current; Indices[ne++] = right; Indices[ne++] = current; Indices[ne++] = below;
                    if (h == side - 1) { Indices[ne++] = belowRight; Indices[ne++] = below; }
                    if (w == side - 1) { Indices[ne++] = right; Indices[ne++] = belowRight; }
                }
        Primitives = [(PT.Points, pointCount), (PT.Triangles, surfaceCount), (PT.Lines, edgeCount)];
    }
}

/// <summary>Spehere 球体 (原点と半径で定義される)</summary>
public class Sphere : Ellipsoid
{
    public double Radius;
    public bool UseDefault { get; set; } = false;

    public Sphere(Vector3DBase o, double radius, Material mat, DrawingMode mode, int slices = 0)
      : this(new V3d(o.X, o.Y, o.Z), radius, mat, mode, slices) { }

    /// <summary>球体 (原点と半径で定義される)　6*(2*slices+1)^2 の頂点が生成される</summary>
    /// <param name="o">中心位置</param>
    /// <param name="radius">半径</param>
    /// <param name="mat">素材</param>
    /// <param name="mode">描画モード</param>
    /// <param name="slices">分割数.　6*(2*slices+1)^2 の頂点が生成される</param>
    public Sphere(V3d o, double radius, Material mat, DrawingMode mode, int slices = 0)
       : base(o, new V3d(radius, 0, 0), new V3d(0, radius, 0), new V3d(0, 0, radius), mat, mode, slices)
    { Radius = radius; UseDefault = slices == 0; }

    public new static int DefaultSlices { get => defaultSlices; set { defaultSlices = value; SetDefaultSphere(); } }
    private static int defaultSlices = 3;

    public static Vertex[] DefaultVertices;
    public static uint[] DefaultIndices;
    public static (PT Type, int Count)[] DefaultPrimitives;

    /// <summary>Default形状ついて、Program番号と(VBO, VAO, EBO)を対応付けるDictionary.</summary>
    static public Dictionary<(int ContextKey, int Program), (int VBO, int VAO, int EBO)> DefaultDictionary { get; set; } = []; // (260319Ch) default sphere VAO は context 単位で分離

    static Sphere() => SetDefaultSphere();
    static void SetDefaultSphere()
    {
        DefaultVertices = null;
        DefaultIndices = null;
        DefaultPrimitives = null;
        var sphere = new Sphere(new V3d(0, 0, 0), 1, new Material(0), DrawingMode.Edges, DefaultSlices);
        DefaultIndices = sphere.Indices;
        DefaultVertices = sphere.Vertices;
        DefaultPrimitives = sphere.Primitives;
    }
}

#endregion

#region パイプ、円錐、円柱

/// <summary>
/// パイプ (始点の位置、始点から終点へのベクトル、始点側の半径, 終点側の半径 で定義される)
/// slicesは高さの分割数, stacksは経線の分割数
/// </summary>
public class Pipe : GLObject
{
    public static (int Slices, int Stacks) Default = (1, 16);

    public double Radius1, Radius2;
    public V3d Origin, Vector;

    public Pipe(Vector3DBase o, Vector3DBase vec, double r1, double r2, Material mat, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
        : this(new V3d(o.X, o.Y, o.Z), new V3d(vec.X, vec.Y, vec.Z), r1, r2, mat, mode, sole, slices, stacks) { }

    public Pipe(in V3d o, in V3d vec, in double r1, in double r2, Material mat, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
        : this(in o, in vec, in r1, in r2, mat, null, mode, sole, slices, stacks) { }

    /// <summary>パイプ</summary>
    /// <param name="o">始点の位置</param>
    /// <param name="vec">始点から終点へのベクトル</param>
    /// <param name="r1">始点側の半径</param>
    /// <param name="r2">終点側の半径</param>
    /// <param name="mat1">素材</param>
    /// <param name="mat2">素材 (指定しない場合はmat1と同じ, 指定した場合は半分がこれになる)</param>
    /// <param name="mode">描画モード</param>
    /// <param name="sole">trueの場合は底面を描画する</param>
    /// <param name="slices">高さの分割数</param>
    /// <param name="stacks">円周の分割数</param>
    public Pipe(in V3d o, in V3d vec, in double r1, in double r2, Material mat1, Material mat2, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
        : base(mat1, mode)
    {
        ShowClippedSection = true;
        Origin = o;
        Vector = vec;
        var rotMat = GLGeometry.CreateRotationFromZ(vec);

        Radius1 = r1;
        Radius2 = r2;
        if (mat2 == null)
        {
            UseFixedArgb = true;
            mat2 = mat1;
        }
        else
            UseFixedArgb = false;

        var height = vec.Length;
        CircumscribedSphereCenter = new V4d(o + vec / 2.0, 1);
        var maxR = Math.Max(r1, r2); // 261216Cl 復活
        //CircumscribedSphereRadius = Math.Max(height / 2, Math.Max(r1, r2)); //Math.Sqrt(height * height / 4 + maxR * maxR); // 261216Cl 変更前: 外接球より小さく、面に垂直な結合が面に「接するだけ」と判定されてクリップされず、境界の外へ突き出ていた
        CircumscribedSphereRadius = Math.Sqrt(height * height / 4 + maxR * maxR); // 261216Cl 変更: 円柱・円錐を包む本当の外接球 (使うのはクリップの判定だけ。Z 順は中心だけを使う)

        if (slices == 0 && stacks == 0)
        {
            if (r1 == r2)//Cylinderの場合
            {
                if (Cylinder.DefaultIndices != null && UseFixedArgb)
                {
                    Vertices = Cylinder.DefaultVertices;
                    Indices = Cylinder.DefaultIndices;
                    Primitives = Cylinder.DefaultPrimitives;
                    ObjectMatrix = new M4d(r1 * new V4d(rotMat.Column0, 0), r1 * new V4d(rotMat.Column1, 0), height * new V4d(rotMat.Column2, 0), new V4d(o, 1)).ToM4f();
                    return;
                }
                slices = Cylinder.Default.Slices;
                stacks = Cylinder.Default.Stacks;
            }
            // 261111Cl 変更前 (無効化): Cone は (r1 = 0, r2 = r) で Pipe を呼ぶので、この r2 == 0 の分岐には入らない (呼び出し元は Cone と Cylinder だけ)。
            //  仮に (r1 > 0, r2 = 0) で入ると、既定の円錐 (頂点が原点) を半径 r2 = 0 で拡大するため形が線に潰れていた。
            //  261111Cl 追記: Cone.Default (描画品質の設定) は、Cone のコンストラクタが分割数 (0, 0) を置き換えて渡すことで効かせる。
            //else if (r2 == 0)//Coneの場合
            //{
            //    if (Cone.DefaultIndices != null && UseFixedArgb)
            //    {
            //        var transMat = new M4d(rotMat) * new M4d(r2, 0, 0, 0, 0, r2, 0, 0, 0, 0, vec.Length, 0, 0, 0, 0, 1);
            //        transMat.Column3 = new V4d(o, 1);
            //
            //        Vertices = Cone.DefaultVertices.Select(vrs => new Vertex(transMat.ToM4f() * new V4f(vrs.Position), rotMat.ToM3f() * vrs.Normal, mat1.Argb)).ToArray();
            //        Indices = Cone.DefaultIndices;
            //        Primitives = Cone.DefaultPrimitives;
            //        return;
            //    }
            //    slices = Cone.Default.Slices;
            //    stacks = Cone.Default.Stacks;
            //}
            else
            {
                slices = Default.Slices;
                stacks = Default.Stacks;
            }
        }

        // 260717Cl 変更: List ベースの多段構築を、サイズ確定済み配列への直接書き込みへ (並び・値は従来と同一。
        // Points プリミティブは従来どおり側面頂点のみを対象とし、底面用の複製頂点は含めない)
        var sideVertexCount = (slices + 1) * stacks;
        var hasTop = sole && r1 > 0;    //始点側の底面
        var hasBottom = sole && r2 > 0; //終点側の底面
        var vertexCount = sideVertexCount + (hasTop ? stacks + 1 : 0) + (hasBottom ? stacks + 1 : 0);
        var v = new V3d[vertexCount];
        var n = new V3d[vertexCount];
        var c = new int[vertexCount];
        var vc = 0;
        //まず側面
        for (int h = 0; h <= slices; h++)
            for (int t = 0; t < stacks; t++)
            {
                var (sin, cos) = Math.SinCos((double)t / stacks * Math.PI * 2);
                double r = r1 * (1 - (double)h / slices) + r2 * h / slices;
                double z = (double)h / slices * height;
                v[vc] = new V3d(r * sin, r * cos, z);
                n[vc] = new V3d(r2 * height * sin, r2 * height * cos, -r2 * (r2 - r1));
                c[vc++] = h < slices / 2 ? mat1.Argb : mat2.Argb;
            }

        var sideIndexCount = slices * stacks * 6;
        Indices = new uint[sideIndexCount * 2 + sideVertexCount + (hasTop ? stacks + 2 : 0) + (hasBottom ? stacks + 2 : 0)];
        var ni = 0;
        for (int h = 0; h < slices; h++)
            for (int t = 0; t < stacks; t++)
            {
                var current = (uint)(h * stacks + t);
                var below = current + (uint)stacks;
                if (t < stacks - 1)
                {
                    Indices[ni++] = current; Indices[ni++] = below; Indices[ni++] = below + 1;
                    Indices[ni++] = current; Indices[ni++] = below + 1; Indices[ni++] = current + 1;
                }
                else
                {
                    Indices[ni++] = current; Indices[ni++] = below; Indices[ni++] = current + 1;
                    Indices[ni++] = current; Indices[ni++] = current + 1; Indices[ni++] = current + 1 - (uint)stacks;
                }
            }
        Array.Copy(Indices, 0, Indices, sideIndexCount, sideIndexCount); //LineLoop も同じ並びを使う
        ni = sideIndexCount * 2;
        for (int i = 0; i < sideVertexCount; i++)
            Indices[ni++] = (uint)i; //Points (側面頂点のみ)

        var prims = new List<(PT Type, int Count)>(5)
        { (PT.Triangles, sideIndexCount), (PT.LineLoop, sideIndexCount), (PT.Points, sideVertexCount) };

        //底面
        if (hasTop)
        {
            //始点側
            var center = vc;
            v[vc] = new V3d(0, 0, 0); n[vc] = -vZ; c[vc++] = mat1.Argb;
            Indices[ni++] = (uint)center;
            for (int t = 0; t < stacks; t++)
            {
                v[vc] = v[t]; n[vc] = -vZ; c[vc++] = mat1.Argb;
                Indices[ni++] = (uint)(vc - 1);
            }
            Indices[ni++] = (uint)(center + 1); //最初のリング頂点へ戻って fan を閉じる
            prims.Add((PT.TriangleFan, stacks + 2));
        }
        if (hasBottom)
        {
            //終点側
            var center = vc;
            v[vc] = new V3d(0, 0, height); n[vc] = vZ; c[vc++] = mat2.Argb;
            Indices[ni++] = (uint)center;
            for (int t = 0; t < stacks; t++)
            {
                v[vc] = v[(slices + 1) * stacks - t - 1]; n[vc] = vZ; c[vc++] = mat2.Argb;
                Indices[ni++] = (uint)(vc - 1);
            }
            Indices[ni++] = (uint)(center + 1);
            prims.Add((PT.TriangleFan, stacks + 2));
        }

        Primitives = [.. prims];

        Vertices = new Vertex[vertexCount];
        for (int i = 0; i < vertexCount; i++)
            Vertices[i] = new Vertex((rotMat * v[i] + o).ToV3f(), (rotMat * n[i]).ToV3f(), c[i]);
    }
}

/// <summary>
/// 円錐 (頂点の位置、頂点からの底面中心のベクトル、半径で定義される)
/// slicesは高さの分割数, stacksは経線の分割数
/// </summary>
public class Cone : Pipe
{
    /// <summary>Default形状ついて、Program番号と(VBO, VAO, EBO)を対応付けるDictionary.</summary>
    static public Dictionary<(int ContextKey, int Program), (int VBO, int VAO, int EBO)> DefaultDictionary { get; set; } = []; // (260319Ch) default cone VAO は context 単位で分離

    private static (int Slices, int Stacks) _Default = (1, 16);
    public new static (int Slices, int Stacks) Default
    {
        get => _Default;
        set
        {
            _Default = value;
            SetDefaultCone();
        }
    }


    public static Vertex[] DefaultVertices;
    public static uint[] DefaultIndices;
    public static (PT Type, int Count)[] DefaultPrimitives;


    public bool UseDefault = false;

    public Cone(Vector3DBase o, Vector3DBase vec, double r, Material mat, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
        : this(new V3d(o.X, o.Y, o.Z), new V3d(vec.X, vec.Y, vec.Z), r, mat, mode, sole, slices, stacks) { UseDefault = slices == 0; }

    /// <summary>円錐</summary>
    /// <param name="o">頂点の位置</param>
    /// <param name="vec">頂点から底面中心へのベクトル</param>
    /// <param name="r">底面の半径</param>
    /// <param name="mat">素材</param>
    /// <param name="mode">描画モード</param>
    /// <param name="sole">trueの場合は底面を描画する</param>
    /// <param name="slices">高さの分割数</param>
    /// <param name="stacks">経線の分割数</param>
    public Cone(in V3d o, in V3d vec, double r, Material mat, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
       //: base(in o, in vec, 0, r, mat, mode, sole, slices, stacks) // 261111Cl 変更前: (0, 0) のまま渡すと Pipe の else 分岐で Pipe.Default が使われ、Cone.Default (描画品質の設定) が効かなかった
       : base(in o, in vec, 0, r, mat, mode, sole,
             slices == 0 && stacks == 0 ? Cone.Default.Slices : slices,
             slices == 0 && stacks == 0 ? Cone.Default.Stacks : stacks) // 261111Cl 変更: 分割数が未指定 (0, 0) なら Cone.Default を使う
    { }

    static Cone()
    {
        SetDefaultCone();
    }
    static void SetDefaultCone()
    {
        DefaultVertices = null;
        DefaultIndices = null;
        DefaultPrimitives = null;
        var cone = new Cone(new V3d(0, 0, 0), new V3d(0, 0, 1), 1, new Material(0), DrawingMode.Edges, true, 0, 0);
        DefaultIndices = cone.Indices;
        DefaultVertices = cone.Vertices;
        DefaultPrimitives = cone.Primitives;
    }

}

/// <summary>
/// 円柱 (始点の位置、始点から終点へのベクトル、半径で定義される)
/// slicesは高さの分割数, stacksは経線の分割数
/// </summary>
public class Cylinder : Pipe
{
    public bool UseDefault { get; set; } = false;
    public Cylinder(Vector3DBase o, Vector3DBase vec, double r, Material mat, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
       : this(new V3d(o.X, o.Y, o.Z), new V3d(vec.X, vec.Y, vec.Z), r, mat, mode, sole, slices, stacks) { }

    public Cylinder(Vector3DBase o, Vector3DBase vec, double r, Material mat1, Material mat2, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
       : this(new V3d(o.X, o.Y, o.Z), new V3d(vec.X, vec.Y, vec.Z), r, mat1, mat2, mode, sole, slices, stacks) { }

    /// <summary>円柱 (始点の位置、始点から終点へのベクトル、半径で定義される)</summary>
    /// <param name="o">始点の位置</param>
    /// <param name="vec">始点から終点へのベクトル</param>
    /// <param name="r">半径</param>
    /// <param name="mat">素材</param>
    /// <param name="mode">描画モード</param>
    /// <param name="sole">trueの場合は底面を描画する</param>
    /// <param name="slices">高さの分割数</param>
    /// <param name="stacks">経線の分割数</param>
    public Cylinder(in V3d o, in V3d vec, in double r, Material mat, in DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
       : base(in o, in vec, r, r, mat, mode, sole, slices, stacks) { UseDefault = slices == 0; }

    public Cylinder(in V3d o, in V3d vec, double r, Material mat1, Material mat2, DrawingMode mode, bool sole = true, int slices = 0, int stacks = 0)
     : base(in o, in vec, r, r, mat1, mat2, mode, sole, slices, stacks) { UseDefault = slices == 0; }


    /// <summary>Default形状ついて、Program番号と(VBO, VAO, EBO)を対応付けるDictionary.</summary>
    static public Dictionary<(int ContextKey, int Program), (int VBO, int VAO, int EBO)> DefaultDictionary { get; set; } = []; // (260319Ch) default cylinder VAO は context 単位で分離

    public new static (int Slices, int Stacks) Default { get => _Default; set { _Default = value; SetDefaultCylinder(); } }
    private static (int Slices, int Stacks) _Default = (1, 16);

#pragma warning disable CA2211 // 非定数フィールドは表示されません
    public static Vertex[] DefaultVertices;
    public static uint[] DefaultIndices;
    public static (PT Type, int Count)[] DefaultPrimitives;
#pragma warning restore CA2211 // 非定数フィールドは表示されません

    static Cylinder() => SetDefaultCylinder();

    static void SetDefaultCylinder()
    {
        DefaultVertices = null;
        DefaultIndices = null;
        DefaultPrimitives = null;
        var cylinder = new Cylinder(new V3d(0, 0, 0), new V3d(0, 0, 1), 1, new Material(0), DrawingMode.Edges, true, 0, 0);
        DefaultIndices = cylinder.Indices;
        DefaultVertices = cylinder.Vertices;
        DefaultPrimitives = cylinder.Primitives;

    }
}

#endregion

#region Torus (ドーナッツ)
/// <summary>Torus (ドーナッツ).  中心(V3)、法線(V3), 大半径(double), 小半径(double)で定義される</summary>
public class Torus : GLObject
{
    public const int DefaultSlices1 = 45;
    public const int DefaultSlices2 = 10;

    public V3d Origin;
    public V3d Normal;
    public double Radius1;
    public double Radius2;

    /// <summary>Torus (ドーナッツ).  中心(V3)、法線(V3), 大半径(double), 小半径(double)で定義される</summary>
    /// <param name="origin">中心位置</param>
    /// <param name="norm">法線</param>
    /// <param name="r1">大半径 (中心からチューブ中心まで)</param>
    /// <param name="r2">小半径 (チューブ断面)</param>
    /// <param name="mat">素材</param>
    /// <param name="mode">描画モード</param>
    /// <param name="slices1">大円周の分割数</param>
    /// <param name="slices2">チューブ断面の分割数</param>
    public Torus(V3d origin, V3d norm, double r1, double r2, Material mat, DrawingMode mode, int slices1 = DefaultSlices1, int slices2 = DefaultSlices2) : base(mat, mode)
    {
        Origin = origin;
        Normal = norm.Normalized();
        Radius1 = r1;
        Radius2 = r2;

        CircumscribedSphereCenter = new V4d(Origin, 1);
        CircumscribedSphereRadius = r1 + r2;

        // 260717Cl 変更: List ベースの多段構築を、サイズ確定済み配列への直接書き込みへ (並び・値は従来と同一)
        //まず、中心(r1,0,0)でx軸に直交し半径r2の円の頂点を計算
        var ringCount = slices1 * slices2;
        var circleVertex = new (V3d Position, V3d Normal)[ringCount];
        for (int i = 0; i < slices2; i++)
        {
            var theta = (double)i / slices2 * 2 * Math.PI;
            var (sin, cos) = Math.SinCos(theta);
            var normal = r2 * new V3d(cos, 0, sin);
            circleVertex[i] = (new V3d(r1, 0, 0) + normal, normal);
        }

        //次に、この円をZ軸の周りに回転させてすべての頂点を計算
        for (int i = 1; i < slices1; i++)
        {
            var rot = M3d.CreateRotationZ((double)i / slices1 * 2 * Math.PI);
            for (int j = 0; j < slices2; j++)
                circleVertex[i * slices2 + j] = (rot * circleVertex[j].Position, rot * circleVertex[j].Normal);
        }

        //すべての頂点を座標変換
        //var transMat = GLGeometry.CreateRotationToZ(norm).ToMatrix4d(); // 261231Cl 変更前
        var transMat = GLGeometry.CreateRotationFromZ(norm).ToMatrix4d(); // 261231Cl 変更: Z 軸を法線 norm へ向ける回転 (Pipe・Disk と同じ。以前は法線の x・y の符号が逆だった)
        transMat.Column3 = new V4d(origin, 1);

        //最後のslices2個は、surfacesやedgeを計算しやすくするための最初のslices2個の複製
        Vertices = new Vertex[ringCount + slices2];
        for (int i = 0; i < ringCount; i++)
        {
            var position = transMat * circleVertex[i].Position.ToV4d();
            var normal = transMat * circleVertex[i].Normal.ToV4d();
            Vertices[i] = new Vertex(position.ToV3f(), normal.ToV3f(), mat.Argb);
        }
        for (int i = 0; i < slices2; i++)
            Vertices[ringCount + i] = Vertices[i];

        //Points → Surfaces → Edges の順で Indices を構築
        var pointCount = Vertices.Length;
        var surfaceCount = slices1 * slices2 * 6;
        var edgeCount = slices1 * slices2 * 4;
        Indices = new uint[pointCount + surfaceCount + edgeCount];
        for (int i = 0; i < pointCount; i++)
            Indices[i] = (uint)i;
        int ns = pointCount, ne = pointCount + surfaceCount;
        var s2 = (uint)slices2;
        for (int i = 0; i < slices1; i++)
            for (int j = 0; j < slices2 - 1; j++)
            {
                var current = (uint)(i * slices2 + j);

                Indices[ns++] = current; Indices[ns++] = current + 1; Indices[ns++] = current + s2 + 1;
                Indices[ns++] = current; Indices[ns++] = current + s2 + 1; Indices[ns++] = current + s2;
                Indices[ne++] = current; Indices[ne++] = current + 1; Indices[ne++] = current; Indices[ne++] = current + s2;

                if (j == 0)
                {
                    Indices[ns++] = current; Indices[ns++] = current + s2; Indices[ns++] = current + 2 * s2 - 1;
                    Indices[ns++] = current; Indices[ns++] = current + 2 * s2 - 1; Indices[ns++] = current + s2 - 1;
                    Indices[ne++] = current; Indices[ne++] = current + s2; Indices[ne++] = current; Indices[ne++] = current + s2 - 1;
                }
            }
        Primitives = [(PT.Points, pointCount), (PT.Triangles, surfaceCount), (PT.Lines, edgeCount)];
    }
}
#endregion

#region メッシュ
/// <summary>メッシュ</summary>
public class Mesh : GLObject
{
    public Mesh(double[] data, int width, Material mat, DrawingMode mode) : base(mat, mode)
    {
        var max = data.Max();
        var height = data.Length / width;
        var scale = Math.Sqrt(data.Length);

        var positions = new V3f[data.Length]; // 260717Cl 変更: List → サイズ確定済み配列
        for (int h = 0; h < height; h++)
            for (int w = 0; w < width; w++)
                positions[h * width + w] = new V3f((float)((w - width / 2.0) / scale), (float)((h - height / 2.0) / scale), (float)(data[h * width + w] / max));

        var minColor = new V4f(0.1f, 0.1f, 1f, 1);
        var maxColor = new V4f(1f, 0.1f, 0.1f, 1);

        Vertices = new Vertex[data.Length];
        var pts = new V3d[5]; // 260717Cl 変更: 毎頂点の List/配列確保をやめバッファを再利用 (GetPlaneEquationFromPoints は即時評価)
        for (int h = 0; h < height; h++)
            for (int w = 0; w < width; w++)
            {
                V3f norm;
                int index = h * width + w;
                if (h == 0 || w == 0 || h == height - 1 || w == width - 1)
                    norm = new V3f(0, 0, 0);
                else
                {
                    pts[0] = positions[index].ToV3d();
                    pts[1] = positions[index - 1].ToV3d();
                    pts[2] = positions[index + 1].ToV3d();
                    pts[3] = positions[index - width].ToV3d();
                    pts[4] = positions[index + width].ToV3d();
                    var param = Geometry.GetPlaneEquationFromPoints(pts);

                    norm = new V3f((float)param.A, (float)param.B, (float)param.C);
                    if (norm[2] < 0)
                        norm = -norm;
                }
                var c = positions[index].Z * maxColor + (1 - positions[index].Z) * minColor;
                Vertices[index] = new Vertex(positions[index], norm, new C4(c.X, c.Y, c.Z, c.W).ToArgb());
            }

        // 260717Cl 変更: List+AddRange → サイズ確定済み配列への直接書き込み
        var indexCount = (height - 1) * (width - 1) * 6;
        Indices = new uint[indexCount];
        var n = 0;
        for (int h = 0; h < height - 1; h++)
            for (int w = 0; w < width - 1; w++)
            {
                var i = (uint)(h * width + w);
                Indices[n++] = i; Indices[n++] = i + 1; Indices[n++] = i + (uint)width + 1;
                Indices[n++] = i; Indices[n++] = i + (uint)width + 1; Indices[n++] = i + (uint)width;
            }
        Primitives = [(PT.Triangles, indexCount)];
    }
}

/// <summary>
/// 頂点ごとの色を使う三角形メッシュ。
/// MasterPattern 3D preview のように大量のセルを 1 個の GLObject へまとめたいときに使う。
/// </summary>
public class ColoredSurfaceMesh : GLObject
{
    public ColoredSurfaceMesh(V3d[] positions, int[] argbs, uint[] indices, Material mat, DrawingMode mode = DrawingMode.Surfaces) : base(mat, mode)
    {
        ArgumentNullException.ThrowIfNull(positions); // 260717Cl 変更: throw ヘルパーで簡潔に
        ArgumentNullException.ThrowIfNull(argbs);
        ArgumentNullException.ThrowIfNull(indices);
        if (positions.Length != argbs.Length)
            throw new ArgumentException("positions and argbs must have the same length.");

        Vertices = GC.AllocateUninitializedArray<Vertex>(positions.Length);
        for (int i = 0; i < positions.Length; i++)
        {
            var pos = positions[i];
            var norm = pos.LengthSquared > 1e-24 ? pos.Normalized() : V3d.UnitZ;
            Vertices[i] = new Vertex(pos.ToV3f(), norm.ToV3f(), argbs[i]);
        }

        Indices = [.. indices];
        Primitives = [(PT.Triangles, indices.Length)];
        UseFixedArgb = false; // (260321Ch) Material 固定色ではなく、各頂点の ARGB を使う
        CircumscribedSphereCenter = new V4d(0, 0, 0, 1);
        CircumscribedSphereRadius = positions.Length == 0 ? 0 : Math.Sqrt(positions.Max(p => p.LengthSquared)); // 260717Cl 変更: sqrt を1回に
    }
}
#endregion

#region 文字オブジェクト
/// <summary>文字オブジェクト</summary>
public class TextObject : GLObject
{
    private static readonly Dictionary<(int ContextKey, int Program, string Text, float FontSize, int Argb, bool WhiteEdge), (int TextureNum, Vertex[] Vertices)> dic = []; // (260319Ch) GL context を跨ぐ text texture 再利用を防ぐ

    //public static readonly Dictionary<(int ContextKey, int Program, int TextureNum), (int VBO, int VAO, int EBO)> DefaultDictionaly = []; // (260319Ch) text VAO/VBO cache も context ごとに分離 // 261230Cl 変更前
    public static readonly Dictionary<(int ContextKey, int Program, int TextureNum, double Popout), (int VBO, int VAO, int EBO)> DefaultDictionaly = []; // 261230Cl 変更: 浮かせ量は頂点の Z に入っているので鍵に加える (場面ごとに消えるので、増えるのは文字と浮かせ量の組の数だけ)

    private static readonly V2f p00 = new(0, 0), p01 = new(0, 1), p10 = new(1, 0), p11 = new(1, 1);
    private static readonly uint[] indices = [0, 1, 2, 3];
    private static readonly (PT, int)[] primitives = [(PT.TriangleFan, 4)];
    private static readonly (float X, float Y)[] whiteEdgeOffsets = [(0f, 0f), (0f, 1f), (0f, 2f), (1f, 2f), (2f, 2f), (2f, 1f), (2f, 0f), (1f, 0f)]; // (260319Ch) 輪郭オフセットは毎回新規配列を作らず共有する

    public int TextureNum = -1;
    public double Popout = 0;
    internal int ContextCacheKey = 0; // (260319Ch) text texture/VAO cache の context 識別子

    // 261231Cl 追加: テクスチャごとの、使っている文字の数。先に新しい文字を作ってから古い物を消す画面や、同じ文字をもう一度登録する画面 (構造ビューアの対称要素の変更) が
    //  あるので、数が 0 になってもすぐには消さず、次に ClearContextCache が呼ばれたときにも 0 なら消す。context の分からない文字 (ContextCacheKey = 0) は数えない
    private static readonly Dictionary<(int ContextKey, int TextureNum), int> textureUsers = [];
    private bool countedAsUser = false;

    /// <summary>261231Cl 追加: テクスチャを使っている数に、この文字を加える (加えてあれば何もしない)</summary>
    internal void AcquireTexture()
    {
        if (countedAsUser || TextureNum == -1 || ContextCacheKey == 0) return;
        countedAsUser = true;
        textureUsers[(ContextCacheKey, TextureNum)] = textureUsers.GetValueOrDefault((ContextCacheKey, TextureNum)) + 1;
    }

    /// <summary>261231Cl 追加: テクスチャを使っている数から、この文字を除く</summary>
    internal void ReleaseTexture()
    {
        if (!countedAsUser) return;
        countedAsUser = false;
        textureUsers[(ContextCacheKey, TextureNum)]--;
    }

    internal static void ClearContextCache(int contextKey)
    {
        if (contextKey == 0)
            return;

        // 261231Cl 追加: どの文字も使っていないテクスチャを GPU から消す (辞書から外すだけだったので、描き直すたびに GPU のメモリが増えていた)
        foreach (var key in textureUsers.Where(e => e.Key.ContextKey == contextKey && e.Value == 0).Select(e => e.Key).ToArray())
        {
            GL.DeleteTexture(key.TextureNum);
            textureUsers.Remove(key);
        }

        var textureKeys = dic.Keys.Where(key => key.ContextKey == contextKey).ToArray(); // (260319Ch) control 切替時に stale text texture を持ち越さない
        // (260319Ch) context sharing 環境では他 control が同じ texture object を参照中の可能性があるため、texture object は削除せず dictionary だけ無効化する
        // 261231Cl: 使っている文字が残っているテクスチャは、その文字が外れた後の、次の呼び出しで消す
        foreach (var key in textureKeys)
            dic.Remove(key);

        var vaoKeys = DefaultDictionaly.Keys.Where(key => key.ContextKey == contextKey).ToArray(); // (260319Ch) text VAO cache も同時にクリアする
        foreach (var key in vaoKeys)
            DefaultDictionaly.Remove(key);
    }

    public TextObject(string text, float fontSize, Vector3DBase position, double popout, bool whiteEdge, Material mat, GLControlAlpha glControl, int program =-1)
        : this(text, fontSize, position.ToOpenTK(), popout, whiteEdge, mat, glControl, program) { }

    public TextObject(string text, float fontSize, in V3d position, double popout, bool whiteEdge, Material mat, int program)
        : this(text, fontSize, position, popout, whiteEdge, mat, null, program) { }

    public TextObject(string text, float fontSize, in V3d position, double popout, bool whiteEdge, Material mat, GLControlAlpha glControl, int program=-1) : base(mat, DrawingMode.Text)
    {
        //if (GLControlAlpha.DisableTextRendering || text==null) return; // 261209Cl 変更前
        // 261209Cl 変更 (ReciPro issue #75): GL が無効のときも作らない。GL の関数が読み込まれていないので GL.GenTexture() が例外になり、
        //  ReciPro の回折シミュレータで 3D 表示を出すと "You need to initialize the OpenGL binding first" の窓が出ていた
        if (GLControlAlpha.DisablingOpenGL || GLControlAlpha.DisableTextRendering || text == null) return;
        text = text.Trim();

        if (text != "" && fontSize > 0) // (260319Ch) 空文字列ではテクスチャ生成に進まない
        {
            if (glControl != null)
            {
                ContextCacheKey = glControl.CacheKey; // (260319Ch) 同じ program 番号でも別 context なら cache を分離する
                if (program == -1)
                {
                    glControl.MakeCurrent();
                    program = glControl.TextProgram > 0 ? glControl.TextProgram : glControl.Program; // (260319Ch) PPLL text は専用 overlay program に戻す
                }
            }
            Indices = indices;
            Primitives = primitives;
            CircumscribedSphereCenter = new V4d(position, 1);
            ObjectMatrix = new M4f(new V4f(1, 0, 0, 0), new V4f(0, 1, 0, 0), new V4f(0, 0, 1, 0), new V4f(position.ToV3f(), 1));
            ShowClippedSection = false;//クリップ断面は表示しない
            Popout = popout;

            if (dic.TryGetValue((ContextCacheKey, program, text, fontSize, mat.Argb, whiteEdge), out var obj))//辞書に登録されている場合
            {
                TextureNum = obj.TextureNum;
                //Vertices = obj.Vertices; // 261230Cl 変更前: 浮かせ量が違っても先に作った頂点を使い、ラベルが原子の球に埋もれるか、浮きすぎていた
                // 261230Cl 変更: 浮かせ量 (頂点の Z) が違うときは、テクスチャはそのまま使い、頂点だけを作り直して登録も新しいほうに替える (登録の数は増えない)
                if (obj.Vertices[0].Position.Z == (float)popout)
                    Vertices = obj.Vertices;
                else
                {
                    var z = (float)popout;
                    Vertices = Array.ConvertAll(obj.Vertices, v => new Vertex(new V3f(v.Position.X, v.Position.Y, z), v.Normal, v.Uv));
                    dic[(ContextCacheKey, program, text, fontSize, mat.Argb, whiteEdge)] = (TextureNum, Vertices);
                }
            }
            else //辞書に登録されていない場合
            {
                using var fnt = new Font(WineCompat.Resolve("Tahoma"), fontSize);// (260319Ch) GDI オブジェクトの解放漏れを防ぐ 260610Cl Wine時フォント切替
                var strSize = TextRenderer.MeasureText(text, fnt, new Size(600, 100),
                    TextFormatFlags.Left); //文字列を描画するときの大体の大きさを計測する

                var fullWidth = strSize.Width;
                var fullHeight = strSize.Height;

                using var bmp = new Bitmap(fullWidth, fullHeight);
                using var g = Graphics.FromImage(bmp);
                g.Clear(Color.Transparent); // (260319Ch) PPLL overlay で背景 alpha が残らないよう bitmap を透明初期化する
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                if (whiteEdge)
                {
                    using var whiteBrush = new SolidBrush(Color.FromArgb(128, Color.White));
                    foreach (var (x, y) in whiteEdgeOffsets)
                        g.DrawString(text, fnt, whiteBrush, new RectangleF(x, y, fullWidth, fullHeight));
                }

                using var textBrush = new SolidBrush(Color.FromArgb(mat.Argb));
                g.DrawString(text, fnt, textBrush, new RectangleF(1f, 1f, fullWidth, fullHeight));

                var argb = BitmapConverter.ToByteRGBA(bmp);// (260319Ch) データの並び順に注意

                #region  余白の部分をトリムする
                // 260717Cl 変更: List.RemoveRange の反復 (O(n²)) をやめ、不透明領域の境界 [top,bottom)×[left,right) を
                // 先に確定してから矩形を一発コピーする (トリム結果は従来と同一)
                var stride = fullWidth * 4;
                int top = 0, bottom = fullHeight, left = 0, right = fullWidth;

                bool isTransparentRow(int row)
                {
                    var rowOffset = row * stride;
                    for (int x = 0; x < fullWidth; x++)
                        if (argb[rowOffset + x * 4 + 3] != 0)
                            return false;
                    return true;
                }
                bool isTransparentColumn(int col)
                {
                    var colOffset = col * 4 + 3;
                    for (int y = top; y < bottom; y++)
                        if (argb[y * stride + colOffset] != 0)
                            return false;
                    return true;
                }

                while (bottom > top && isTransparentRow(top)) top++;
                while (bottom > top && isTransparentRow(bottom - 1)) bottom--;
                while (right > left && isTransparentColumn(left)) left++;
                while (right > left && isTransparentColumn(right - 1)) right--;

                var width = right - left;
                var height = bottom - top;
                if (width == 0 || height == 0)
                {
                    Primitives = null; // 261231Cl 追加: 描く物なしにする (頂点が無いまま描画へ進み、KeyNotFoundException になっていた)
                    return; // (260319Ch) 全透明テクスチャは GPU リソースを作らない
                }

                var trimmed = GC.AllocateUninitializedArray<byte>(width * height * 4);
                for (int y = 0; y < height; y++)
                    System.Buffer.BlockCopy(argb, (top + y) * stride + left * 4, trimmed, y * width * 4, width * 4); //System. は OpenTK の Buffer enum との衝突回避
                #endregion

                TextureNum = GL.GenTexture();
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0); // (260319Ch) PPLL 用 clearBuf が bind 済みでも text bitmap は CPU メモリから直接 upload する
                GL.BindTexture(TextureTarget.Texture2D, TextureNum);
                //テクスチャ用バッファに色情報を流し込む
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, trimmed);
                // 260717Cl 移動: texture parameter は texture object の状態なので、描画毎ではなく生成時に1回だけ設定する
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
                // テクスチャのアンバインド
                GL.BindTexture(TextureTarget.Texture2D, 0);

                Vertices =
                [
                        new Vertex(new V3f(-width / 2f, +height / 2f, (float)popout), new V3f() ,p00),
                        new Vertex(new V3f(+width / 2f, +height / 2f, (float)popout), new V3f() ,p10),
                        new Vertex(new V3f(+width / 2f, -height / 2f, (float)popout), new V3f() ,p11),
                        new Vertex(new V3f(-width / 2f, -height / 2f, (float)popout), new V3f() ,p01)
                 ];

                //辞書に登録
                dic.Add((ContextCacheKey, program, text, fontSize, mat.Argb, whiteEdge), (TextureNum, Vertices));
            }
            AcquireTexture(); // 261231Cl 追加
        }

    }

}
#endregion
