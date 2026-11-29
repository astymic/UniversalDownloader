using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UniversalDownloader.Services
{
    /// <summary>
    /// Helper for Windows NTFS sparse file allocation.
    /// Calling FSCTL_SET_SPARSE enables instant file preallocation (0 ms)
    /// without zero-filling disks or stalling parallel out-of-order writes.
    /// </summary>
    public static class SparseFileHelper
    {
        private const uint FSCTL_SET_SPARSE = 0x000900C4;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        /// <summary>
        /// Marks the file handle as a sparse file on Windows NTFS.
        /// Returns true if successful or false if not supported.
        /// </summary>
        public static bool MarkSparse(SafeFileHandle handle)
        {
            if (!OperatingSystem.IsWindows() || handle.IsInvalid || handle.IsClosed)
                return false;

            try
            {
                return DeviceIoControl(
                    handle,
                    FSCTL_SET_SPARSE,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Preallocates a file on disk to a target length using sparse allocation.
        /// </summary>
        public static SafeFileHandle CreateSparseFile(string filePath, long totalLength)
        {
            // Open with ReadWrite share to allow concurrent RandomAccess writes
            var fileStream = new FileStream(
                filePath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.ReadWrite,
                4096,
                FileOptions.Asynchronous);

            var handle = fileStream.SafeFileHandle;
            
            // Mark sparse on NTFS
            MarkSparse(handle);

            // Instant length expansion without zero-fill penalty
            if (totalLength > 0)
            {
                fileStream.SetLength(totalLength);
            }

            return handle;
        }
    }
}
