using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MogDub.Core;

public static class NativeFileDialog
{
    private const int MaxFileChars = 4096;
    private const int OfnNoChangeDir = 0x00000008;
    private const int OfnPathMustExist = 0x00000800;
    private const int OfnFileMustExist = 0x00001000;
    private const int OfnExplorer = 0x00080000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int StructSize;
        public nint HwndOwner;
        public nint HInstance;
        public string? Filter;
        public nint CustomFilter;
        public int MaxCustomFilter;
        public int FilterIndex;
        public nint File;
        public int MaxFile;
        public nint FileTitle;
        public int MaxFileTitle;
        public string? InitialDir;
        public string? Title;
        public int Flags;
        public short FileOffset;
        public short FileExtension;
        public string? DefExt;
        public nint CustData;
        public nint Hook;
        public string? TemplateName;
        public nint PvReserved;
        public int DwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OpenFileName ofn);

    public static Task<string?> PickJsonFileAsync(string title, string? initialDir = null)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            var fileBuffer = nint.Zero;
            try
            {
                var byteLen = MaxFileChars * sizeof(char);
                fileBuffer = Marshal.AllocHGlobal(byteLen);
                unsafe
                {
                    new Span<byte>((void*)fileBuffer, byteLen).Clear();
                }

                var resolvedInitialDir = !string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir)
                    ? initialDir
                    : null;

                var ofn = new OpenFileName
                {
                    StructSize = Marshal.SizeOf<OpenFileName>(),
                    HwndOwner = nint.Zero,
                    Filter = "JSON 文件 (*.json)\0*.json\0所有文件 (*.*)\0*.*\0\0",
                    FilterIndex = 1,
                    File = fileBuffer,
                    MaxFile = MaxFileChars,
                    InitialDir = resolvedInitialDir,
                    Title = string.IsNullOrWhiteSpace(title) ? "选择 JSON 翻译文件" : title,
                    DefExt = "json",
                    Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir,
                };

                var ok = GetOpenFileNameW(ref ofn);
                var picked = ok ? Marshal.PtrToStringUni(fileBuffer) : null;
                tcs.TrySetResult(string.IsNullOrWhiteSpace(picked) ? null : picked);
            }
            catch
            {
                tcs.TrySetResult(null);
            }
            finally
            {
                if (fileBuffer != nint.Zero)
                {
                    Marshal.FreeHGlobal(fileBuffer);
                }
            }
        })
        {
            IsBackground = true,
            Name = "MogDub.NativeFileDialog",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return tcs.Task;
    }
}
