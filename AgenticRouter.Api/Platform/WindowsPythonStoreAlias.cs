using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgenticRouter.Api.Platform;

internal static partial class WindowsPythonStoreAlias
{
  private const uint OpenExisting = 3;
  private const uint ShareReadWriteDelete = 7;
  private const uint OpenReparsePoint = 0x00200000;
  private const uint GetReparsePoint = 0x000900A8;
  private const uint AppExecutionLink = 0x8000001B;
  private const string AppInstallerPackage = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";

  public static bool IsRedirector(string executable)
  {
    if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(executable)) return false;
    var name = Path.GetFileName(executable);
    if (!name.Equals("python3.exe", StringComparison.OrdinalIgnoreCase)
      && !name.Equals("python.exe", StringComparison.OrdinalIgnoreCase)) return false;

    var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "Microsoft", "WindowsApps");
    if (!string.Equals(Path.GetDirectoryName(executable), windowsApps, StringComparison.OrdinalIgnoreCase)) return false;

    using var file = CreateFile(executable, 0, ShareReadWriteDelete, 0, OpenExisting, OpenReparsePoint, 0);
    if (file.IsInvalid) return false;

    // An app execution link starts with an 8-byte reparse header, followed by
    // the link version and UTF-16 strings for the package, app and executable.
    var bytes = new byte[16 * 1024];
    if (!DeviceIoControl(file, GetReparsePoint, 0, 0, bytes, bytes.Length, out var size, 0) || size < 12
      || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != AppExecutionLink) return false;
    var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4));
    if (length < 4 || length + 8 > size || (length & 1) != 0) return false;

    var fields = Encoding.Unicode.GetString(bytes, 12, length - 4).Split('\0');
    return fields.Length >= 3 && fields[0].Equals(AppInstallerPackage, StringComparison.OrdinalIgnoreCase)
      && fields[1].Equals(AppInstallerPackage + "!PythonRedirector", StringComparison.OrdinalIgnoreCase)
      && Path.GetFileName(fields[2]).Equals("AppInstallerPythonRedirector.exe", StringComparison.OrdinalIgnoreCase);
  }

  [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
  private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security,
    uint disposition, uint flags, nint template);

  [LibraryImport("kernel32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool DeviceIoControl(SafeFileHandle file, uint control, nint input, int inputSize,
    [Out] byte[] output, int outputSize, out int returnedSize, nint overlapped);
}
