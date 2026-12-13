function Initialize-RestoreDpapiNative {
    if (-not ("RestoreDpapiNative" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class RestoreDpapiNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Unprotect(byte[] data, bool localMachine)
    {
        DataBlob input = new DataBlob();
        DataBlob output = new DataBlob();
        input.cbData = data.Length;
        input.pbData = Marshal.AllocHGlobal(data.Length);

        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            int flags = localMachine ? 0x4 : 0;
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags, ref output))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            byte[] plainData = new byte[output.cbData];
            Marshal.Copy(output.pbData, plainData, 0, output.cbData);
            return plainData;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }
}
"@
    }
}

function Copy-RestoredBackupFile {
    param(
        [string]$SourcePath,
        [string]$DestinationPath,
        [string]$Scope
    )

    if ($SourcePath.EndsWith(".protected", [StringComparison]::OrdinalIgnoreCase)) {
        Initialize-RestoreDpapiNative
        $protectedBytes = [IO.File]::ReadAllBytes($SourcePath)
        $plainBytes = [RestoreDpapiNative]::Unprotect($protectedBytes, $Scope -eq "LocalMachine")
        try {
            [IO.File]::WriteAllBytes($DestinationPath, $plainBytes)
            Assert-SqliteRecoveryEncryption $DestinationPath
        }
        finally {
            [Array]::Clear($plainBytes, 0, $plainBytes.Length)
        }
        return
    }

    Copy-Item -LiteralPath $SourcePath -Destination $DestinationPath -Force
}
