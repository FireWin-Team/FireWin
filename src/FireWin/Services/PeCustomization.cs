using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ManagedWimLib;

namespace FireWin.Services;

/// <summary>本次制作的 PE 自定义项（只作用于当前这次制作，不做持久化）。</summary>
public sealed class PeBuildOptions
{
    /// <summary>启动分区大小（MB）；为空时按内置 PE 体积自动计算。仅「全新制作」生效。</summary>
    public int? BootPartitionMb { get; init; }

    /// <summary>不写入 PE 的内置工具目录名（对应 payload\pe\Tools\Apps 下的子目录）。</summary>
    public IReadOnlyList<string> ExcludedApps { get; init; } = Array.Empty<string>();

    /// <summary>自定义 PE 壁纸（BMP 文件路径）；为空时使用内置壁纸。</summary>
    public string? WallpaperPath { get; init; }

    /// <summary>是否需要重新生成 boot.wim（仅启动分区大小不影响 WIM 内容）。</summary>
    public bool ModifiesWim =>
        ExcludedApps.Count > 0 || !string.IsNullOrWhiteSpace(WallpaperPath);
}

/// <summary>
/// 按用户的「高级选项」生成定制版 boot.wim：
///   1. 复制内置 boot.wim 到临时目录；
///   2. 用 wimlib 删除不需要的内置工具（Tools\Apps\*）；
///   3. 需要换壁纸时，改写 FireWinPE.exe 的 BITMAP 资源后替换回 WIM；
///   4. Overwrite(Rebuild) 重写 WIM，回收被删文件占用的空间。
/// 无自定义项时返回 null（调用方按内置 PE 处理），临时文件由 <see cref="Cleanup"/> 清理。
/// </summary>
public static class PeCustomization
{
    /// <summary>PE 程序中壁纸位图的资源 ID（pe\res\resource.h：IDB_BACKGROUND）。</summary>
    private const int BackgroundBitmapId = 101;

    private const int RtBitmap = 2;

    /// <summary>壁纸超过该宽度时等比缩小，避免 PE 体积无谓膨胀。</summary>
    private const int MaxWallpaperWidth = 1920;

    /// <summary>读出内置工具列表（payload\pe\Tools\Apps 下的目录名，按名称排序）。</summary>
    public static List<string> ListApps()
    {
        string appsDirectory = Path.Combine(BundledPayload.PeDirectory, "Tools", "Apps");
        if (!Directory.Exists(appsDirectory))
        {
            return new List<string>();
        }

        try
        {
            return Directory.EnumerateDirectories(appsDirectory)
                .Select(directory => Path.GetFileName(directory))
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(name => name!)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException)
        {
            return new List<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// 生成定制版 boot.wim，返回临时文件路径；没有任何自定义项时返回 null。
    /// 调用方必须在使用完后调用 <see cref="Cleanup"/>（失败时本方法会自行清理）。
    /// </summary>
    public static string? BuildWim(PeBuildOptions? options, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (options is null || !options.ModifiesWim)
        {
            return null;
        }

        string sourceWim = Path.Combine(BundledPayload.PeDirectory, "boot.wim");
        if (!File.Exists(sourceWim))
        {
            throw new DeployException("内置 PE 资源不完整（缺 boot.wim），无法应用自定义设置。");
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), "firewin-pe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string tempWim = Path.Combine(tempDirectory, "boot.wim");

        bool completed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report("正在准备定制 PE（复制内置 boot.wim，约 1 GB）…");
            File.Copy(sourceWim, tempWim, overwrite: true);

            if (!WimInitService.IsInitialized)
            {
                new WimInitService().EnsureInitialized();
            }

            int imageIndex;
            using (Wim wim = Wim.OpenWim(tempWim, OpenFlags.WriteAccess))
            {
                WimInfo info = wim.GetWimInfo();
                if (info.ImageCount == 0)
                {
                    throw new DeployException("内置 boot.wim 中没有映像，无法应用自定义设置。");
                }

                imageIndex = info.BootIndex > 0 && info.BootIndex <= info.ImageCount
                    ? (int)info.BootIndex
                    : 1;

                foreach (string app in options.ExcludedApps
                             .Where(name => !string.IsNullOrWhiteSpace(name))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string wimPath = "/Tools/Apps/" + app.Trim('/');
                    if (!wim.DirExists(imageIndex, wimPath))
                    {
                        progress.Report($"跳过不存在的工具：{app}");
                        continue;
                    }

                    progress.Report($"从 PE 中移除内置工具：{app}");
                    wim.DeletePath(imageIndex, wimPath, DeleteFlags.Recursive);
                }

                if (!string.IsNullOrWhiteSpace(options.WallpaperPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress.Report("正在替换 PE 壁纸…");
                    string patchedExe = Path.Combine(tempDirectory, "FireWinPE.exe");
                    File.Copy(
                        Path.Combine(BundledPayload.PeDirectory, "Tools", "FireWinPE.exe"),
                        patchedExe,
                        overwrite: true);
                    PatchBitmapResource(patchedExe, options.WallpaperPath!);

                    // 同路径写入即覆盖 WIM 内的 FireWinPE.exe
                    wim.UpdateImage(
                        imageIndex,
                        UpdateCommand.SetAdd(patchedExe, "/Tools/FireWinPE.exe", null!, AddFlags.None),
                        UpdateFlags.None);
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress.Report("正在重写定制 PE（回收被移除工具的空间，可能需要数分钟）…");
                wim.Overwrite(WriteFlags.Rebuild, (uint)Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
            }

            completed = true;
            progress.Report("✓ 定制 PE 已生成。");
            return tempWim;
        }
        catch (WimLibException ex)
        {
            throw new DeployException("生成定制 PE 失败：" + ex.Message);
        }
        finally
        {
            if (!completed)
            {
                TryDeleteDirectory(tempDirectory);
            }
        }
    }

    /// <summary>删除 <see cref="BuildWim"/> 产生的临时目录；null 时忽略。</summary>
    public static void Cleanup(string? customWimPath)
    {
        if (string.IsNullOrEmpty(customWimPath))
        {
            return;
        }

        string? directory = Path.GetDirectoryName(customWimPath);
        if (!string.IsNullOrEmpty(directory) &&
            directory.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteDirectory(directory);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响制作结果
        }
    }

    #region 壁纸资源替换

    /// <summary>
    /// 把 BMP 图片写成 PE 程序的 IDB_BACKGROUND 资源。
    /// 资源数据是裸 DIB（BITMAPINFOHEADER + 像素，不含文件头），且必须沿用原有语言 ID，
    /// 否则 UpdateResource 会新增一份资源而不是替换，LoadImage 仍会读到旧壁纸。
    /// </summary>
    private static void PatchBitmapResource(string exePath, string wallpaperPath)
    {
        byte[] dib = ConvertToDib(wallpaperPath);

        IntPtr module = NativeMethods.LoadLibraryEx(
            exePath, IntPtr.Zero, NativeMethods.LoadLibraryAsDatafile | NativeMethods.LoadLibraryAsImageResource);
        if (module == IntPtr.Zero)
        {
            throw new DeployException("无法读取 PE 程序资源：" + LastError());
        }

        ushort language = 0;
        try
        {
            NativeMethods.EnumResourceLanguages(
                module,
                (IntPtr)RtBitmap,
                (IntPtr)BackgroundBitmapId,
                (_, _, _, lang, _) =>
                {
                    language = lang;
                    return false;
                },
                IntPtr.Zero);
        }
        finally
        {
            NativeMethods.FreeLibrary(module);
        }

        IntPtr update = NativeMethods.BeginUpdateResource(exePath, false);
        if (update == IntPtr.Zero)
        {
            throw new DeployException("无法写入 PE 程序资源：" + LastError());
        }

        if (!NativeMethods.UpdateResource(
                update, (IntPtr)RtBitmap, (IntPtr)BackgroundBitmapId, language, dib, (uint)dib.Length))
        {
            string error = LastError();
            NativeMethods.EndUpdateResource(update, discard: true);
            throw new DeployException("替换 PE 壁纸失败：" + error);
        }

        if (!NativeMethods.EndUpdateResource(update, discard: false))
        {
            throw new DeployException("保存 PE 壁纸失败：" + LastError());
        }
    }

    /// <summary>把任意 BMP 解码成 32 位、自下而上的 DIB（GDI LoadImage/StretchBlt 可直接使用）。</summary>
    private static byte[] ConvertToDib(string wallpaperPath)
    {
        BitmapSource source;
        try
        {
            BitmapFrame frame = BitmapFrame.Create(
                new Uri(Path.GetFullPath(wallpaperPath)),
                BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
            source = frame.Format == PixelFormats.Bgra32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException)
        {
            throw new DeployException($"壁纸不是有效的图片文件：{wallpaperPath}\n{ex.Message}");
        }

        if (source.PixelWidth > MaxWallpaperWidth)
        {
            double scale = (double)MaxWallpaperWidth / source.PixelWidth;
            source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        int width = source.PixelWidth;
        int height = source.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            throw new DeployException($"壁纸尺寸无效：{wallpaperPath}");
        }

        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        source.CopyPixels(pixels, stride, 0);

        // GDI 的 StretchBlt 忽略 alpha 通道，统一置为不透明，避免带透明像素的壁纸显示发黑
        for (int i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 0xFF;
        }

        byte[] dib = new byte[40 + pixels.Length];
        WriteLE32(dib, 0, 40);                    // biSize
        WriteLE32(dib, 4, (uint)width);           // biWidth
        WriteLE32(dib, 8, (uint)height);          // biHeight（正数 = 自下而上）
        WriteLE16(dib, 12, 1);                    // biPlanes
        WriteLE16(dib, 14, 32);                   // biBitCount
        WriteLE32(dib, 16, 0);                    // biCompression = BI_RGB
        WriteLE32(dib, 20, (uint)pixels.Length);  // biSizeImage

        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(pixels, y * stride, dib, 40 + (height - 1 - y) * stride, stride);
        }

        return dib;
    }

    private static void WriteLE16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteLE32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static string LastError() =>
        new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;

    private delegate bool EnumResLangProc(IntPtr hModule, IntPtr type, IntPtr name, ushort language, IntPtr param);

    private static class NativeMethods
    {
        public const uint LoadLibraryAsDatafile = 0x00000002;
        public const uint LoadLibraryAsImageResource = 0x00000020;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FreeLibrary(IntPtr module);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumResourceLanguages(
            IntPtr module, IntPtr type, IntPtr name, EnumResLangProc callback, IntPtr param);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr BeginUpdateResource(string fileName, [MarshalAs(UnmanagedType.Bool)] bool deleteExistingResources);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateResource(
            IntPtr update, IntPtr type, IntPtr name, ushort language, byte[] data, uint dataSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EndUpdateResource(IntPtr update, [MarshalAs(UnmanagedType.Bool)] bool discard);
    }

    #endregion
}
