using System.Runtime.InteropServices;
using System.Text;

// 小工具：用 Windows 自带的 d3dcompiler_47.dll 把 HLSL 编译为 WPF 可用的 ps_3_0 字节码（.ps）。
// 用法：dotnet run --project tools/ShaderCompiler -- <input.hlsl> <output.ps> [entry=main] [target=ps_3_0]
internal static class Program
{
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        byte[] pSrcData, IntPtr SrcDataSize, string? pSourceName,
        IntPtr pDefines, IntPtr pInclude, string pEntrypoint, string pTarget,
        uint Flags1, uint Flags2, out IntPtr ppCode, out IntPtr ppErrorMsgs);

    [DllImport("d3dcompiler_47.dll")]
    private static extern IntPtr D3DDisassemble(IntPtr pSrcData, IntPtr SrcDataSize, uint Flags, string? szComments, out IntPtr ppDisassembly);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointerFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferSizeFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(IntPtr self);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    private static byte[]? BlobBytes(IntPtr blob)
    {
        if (blob == IntPtr.Zero) return null;
        var vtbl = Marshal.ReadIntPtr(blob);
        int n = IntPtr.Size;
        var getPtr = Marshal.GetDelegateForFunctionPointer<GetBufferPointerFn>(Marshal.ReadIntPtr(vtbl, 3 * n));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSizeFn>(Marshal.ReadIntPtr(vtbl, 4 * n));
        int size = checked((int)getSize(blob));
        var bytes = new byte[size];
        Marshal.Copy(getPtr(blob), bytes, 0, size);
        return bytes;
    }

    private static void ReleaseBlob(IntPtr blob)
    {
        if (blob == IntPtr.Zero) return;
        var vtbl = Marshal.ReadIntPtr(blob);
        var release = Marshal.GetDelegateForFunctionPointer<ReleaseFn>(Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
        release(blob);
    }

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: ShaderCompiler <input.hlsl> <output.ps> [entry=main] [target=ps_3_0]");
            return 2;
        }
        string input = Path.GetFullPath(args[0]);
        string output = Path.GetFullPath(args[1]);
        string entry = args.Length > 2 ? args[2] : "main";
        string target = args.Length > 3 ? args[3] : "ps_3_0";

        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        // 确保优先加载到系统目录里的 d3dcompiler_47.dll
        if (LoadLibrary("d3dcompiler_47.dll") == IntPtr.Zero)
        {
            Console.Error.WriteLine("找不到 d3dcompiler_47.dll");
            return 3;
        }

        byte[] src = File.ReadAllBytes(input);
        IntPtr code = IntPtr.Zero, err = IntPtr.Zero;
        // 0x8000 = OPTIMIZATION_LEVEL3，0x1000 = ENABLE_BACKWARDS_COMPATIBILITY（允许 WPF 需要的 sampler2D 语法）
        int hr = D3DCompile(src, (IntPtr)src.Length, input, IntPtr.Zero, IntPtr.Zero, entry, target, 0x9000, 0, out code, out err);
        string? errText = null;
        if (err != IntPtr.Zero)
        {
            var eb = BlobBytes(err);
            if (eb != null) errText = Encoding.ASCII.GetString(eb).Trim();
            ReleaseBlob(err);
        }
        if (hr != 0 || code == IntPtr.Zero)
        {
            Console.Error.WriteLine($"编译失败 (0x{hr:X8})");
            if (!string.IsNullOrEmpty(errText)) Console.Error.WriteLine(errText);
            ReleaseBlob(code);
            return 1;
        }

        var bytes = BlobBytes(code)!;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllBytes(output, bytes);
        Console.WriteLine($"编译成功: {output} ({bytes.Length} 字节, {target}, 入口 {entry})");
        if (!string.IsNullOrEmpty(errText)) Console.WriteLine("编译器提示: " + errText);
        if (Environment.GetEnvironmentVariable("SHADER_DUMP") == "1")
        {
            byte[] raw = bytes;
            IntPtr rawPtr = Marshal.AllocHGlobal(raw.Length);
            Marshal.Copy(raw, 0, rawPtr, raw.Length);
            IntPtr dis = IntPtr.Zero;
            if (D3DDisassemble(rawPtr, (IntPtr)raw.Length, 0, null, out dis) == 0 && dis != IntPtr.Zero)
            {
                var db = BlobBytes(dis);
                if (db != null) Console.WriteLine(Encoding.ASCII.GetString(db));
                ReleaseBlob(dis);
            }
            Marshal.FreeHGlobal(rawPtr);
        }
        ReleaseBlob(code);
        return 0;
    }
}