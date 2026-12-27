using System.ComponentModel;
using System.Runtime.InteropServices;

namespace StorageDb.Printing;

/// <summary>Sends raw bytes (ESC/POS) to a Windows print queue, bypassing the driver.</summary>
public static class RawPrinter
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private class DocInfo
    {
        public string? pDocName;
        public string? pOutputFile;
        public string? pDataType;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string name, out IntPtr handle, IntPtr defaults);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDocPrinter(IntPtr handle, int level, DocInfo info);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr handle, byte[] data, int count, out int written);

    /// <summary>Runs the send on a worker and gives up after <paramref name="timeoutSeconds"/> so a stuck queue or USB port cannot hang the app.</summary>
    public static void Send(string printerName, byte[] data, string docName = "storage-db", int timeoutSeconds = 20)
    {
        var task = Task.Run(() => SendCore(printerName, data, docName));
        if (!task.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
            throw new TimeoutException($"Printer '{printerName}' did not accept the job within {timeoutSeconds} s. Check that it is on and the Windows print queue is empty.");
        task.GetAwaiter().GetResult();
    }

    private static void SendCore(string printerName, byte[] data, string docName)
    {
        if (!OpenPrinter(printerName, out var h, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open printer '{printerName}'");
        try
        {
            if (StartDocPrinter(h, 1, new DocInfo { pDocName = docName, pDataType = "RAW" }) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            StartPagePrinter(h);
            if (!WritePrinter(h, data, data.Length, out var written) || written != data.Length)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WritePrinter failed");
            EndPagePrinter(h);
            EndDocPrinter(h);
        }
        finally
        {
            ClosePrinter(h);
        }
    }
}
