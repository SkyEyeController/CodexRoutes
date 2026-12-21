param(
    [string]$ExePath = (Join-Path $PSScriptRoot '..\CodexRoutes.exe'),
    [switch]$Preview
)
$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath $ExePath -ErrorAction Stop).FullName
$previewDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'build'
if ($Preview) { [System.IO.Directory]::CreateDirectory($previewDir) | Out-Null }

if (-not ('CodexRoutes.IconCheck' -as [type])) {
    $refs = if ($PSVersionTable.PSEdition -eq 'Core') {
        'System.Drawing.Common', 'System.Drawing.Primitives', 'System.ComponentModel.Primitives'
        'System.Private.Windows.Core', 'System.Private.Windows.GdiPlus' | Where-Object {
            Test-Path -LiteralPath (Join-Path $PSHOME "$_.dll")
        }
    } else { 'System.Drawing' }
    Add-Type -ReferencedAssemblies $refs -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CodexRoutes {
    public static class IconCheck {
        private delegate bool Visit(IntPtr module, IntPtr type, IntPtr name, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumResourceNames(IntPtr module, IntPtr type, Visit visit, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
        [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr info);
        [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr info);
        [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint PrivateExtractIcons(string path, int index, int width, int height,
            out IntPtr icon, out uint id, uint count, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

        // Check RT_GROUP_ICON too: extraction alone may scale a smaller image.
        public static bool[] NativeSizes(string path) {
            IntPtr module = LoadLibraryEx(path, IntPtr.Zero, 2); // LOAD_LIBRARY_AS_DATAFILE, never execute
            if (module == IntPtr.Zero) throw new Exception("Cannot open the executable as data.");
            try {
                bool[] sizes = new bool[257];
                EnumResourceNames(module, (IntPtr)14, delegate(IntPtr m, IntPtr type, IntPtr name, IntPtr unused) {
                    IntPtr info = FindResource(m, name, type);
                    uint bytes = SizeofResource(m, info);
                    IntPtr p = LockResource(LoadResource(m, info));
                    if (p == IntPtr.Zero || bytes < 6) return false;
                    int count = Marshal.ReadInt16(p, 4);
                    for (int i = 0; i < count && 6 + 14 * (i + 1) <= bytes; i++) {
                        int offset = 6 + i * 14;
                        int w = Marshal.ReadByte(p, offset);
                        if (w == Marshal.ReadByte(p, offset + 1)) sizes[w == 0 ? 256 : w] = true;
                    }
                    return false; // first icon group, same as index zero below
                }, IntPtr.Zero);
                return sizes;
            } finally { FreeLibrary(module); }
        }

        public static string Check(string path, int size, string preview) {
            IntPtr handle = IntPtr.Zero;
            uint id;
            try {
                if (PrivateExtractIcons(path, 0, size, size, out handle, out id, 1, 0) != 1 || handle == IntPtr.Zero)
                    throw new Exception("Icon extraction failed at " + size);
                using (Icon icon = Icon.FromHandle(handle))
                using (Bitmap image = icon.ToBitmap()) {
                    if (image.Width != size || image.Height != size) throw new Exception("Wrong size at " + size);
                    int visible = 0, teal = 0, min = 255, max = 0;
                    for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) {
                        Color p = image.GetPixel(x, y);
                        if (p.A < 128) continue;
                        visible++;
                        int light = (p.R + p.G + p.B) / 3;
                        min = Math.Min(min, light);
                        max = Math.Max(max, light);
                        if (p.G >= 90 && p.G - p.R >= 28 && p.B - p.R >= 12 && p.B <= p.G + 35) teal++;
                    }
                    if (!String.IsNullOrEmpty(preview)) image.Save(preview, ImageFormat.Png);
                    if (visible < size * size / 10 || teal < size * size / 100 || max - min < 25)
                        throw new Exception("Missing or unrecognizable teal artwork at " + size);
                    return String.Format("PASS {0}x{0}: {1} visible, {2} teal pixels", size, visible, teal);
                }
            } finally { if (handle != IntPtr.Zero) DestroyIcon(handle); }
        }
    }
}
'@
}

$native = [CodexRoutes.IconCheck]::NativeSizes($exe)
foreach ($size in 16, 20, 24, 32, 40, 48, 64, 96, 128, 256) {
    if (-not $native[$size]) { throw "Missing native $($size)x$size icon in EXE." }
    $png = if ($Preview) { Join-Path $previewDir "icon-$size.png" } else { '' }
    [CodexRoutes.IconCheck]::Check($exe, $size, $png)
}
