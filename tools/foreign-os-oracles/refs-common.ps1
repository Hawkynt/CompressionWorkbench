# Helpers shared by the ReFS oracle scripts; they use the caller's $WorkDir and $Probe.

function Invoke-Probe([string[]] $Arguments) {
  & dotnet run $Probe -- @Arguments
  if ($LASTEXITCODE -ne 0) { throw "probe failed: $Arguments" }
}

function New-RefsVhd([string] $Path, [int] $SizeMb, [hashtable] $Format) {
  if (Test-Path $Path) { Remove-Item $Path -Force }
  "create vdisk file=`"$Path`" maximum=$SizeMb type=fixed" | Set-Content "$WorkDir\dp.txt" -Encoding ascii
  diskpart /s "$WorkDir\dp.txt" | Out-Null
  $image = Mount-DiskImage -ImagePath $Path -PassThru
  $disk = $image | Get-Disk
  Initialize-Disk -Number $disk.Number -PartitionStyle MBR
  $part = New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
  $fmt = @{ Partition = $part; FileSystem = 'ReFS'; NewFileSystemLabel = 'CWB'; Confirm = $false; Force = $true }
  foreach ($k in $Format.Keys) { $fmt[$k] = $Format[$k] }
  Format-Volume @fmt | Out-Null
  $part = Get-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber
  return [pscustomobject]@{ Image = $image; Partition = $part; Letter = $part.DriveLetter }
}

function Get-Manifest([string] $Root) {
  Get-ChildItem -LiteralPath $Root -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch 'System Volume Information' } |
    ForEach-Object {
      [pscustomobject]@{
        path   = $_.FullName.Substring($Root.Length).TrimStart('\').Replace('\', '/')
        size   = $_.Length
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
      }
    } | Sort-Object path
}

function Copy-Partition([string] $Vhd, [long] $Offset, [long] $Length, [string] $Target) {
  $src = [IO.File]::OpenRead($Vhd)
  $dst = [IO.File]::Create($Target)
  try {
    $src.Position = $Offset
    $buffer = New-Object byte[] (4MB)
    $left = $Length
    while ($left -gt 0) {
      # [long] both: a partition over 2 GiB does not fit the Int32 overload.
      $n = $src.Read($buffer, 0, [int][Math]::Min([long]$buffer.Length, [long]$left))
      if ($n -le 0) { throw 'short read' }
      $dst.Write($buffer, 0, $n); $left -= $n
    }
  } finally { $src.Dispose(); $dst.Dispose() }
}

function Write-Partition([string] $Vhd, [long] $Offset, [string] $Source) {
  $dst = [IO.File]::Open($Vhd, 'Open', 'ReadWrite')
  $src = [IO.File]::OpenRead($Source)
  try { $dst.Position = $Offset; $src.CopyTo($dst) } finally { $src.Dispose(); $dst.Dispose() }
}

# Block clone of a whole file onto an existing one of the same length
# (FSCTL_DUPLICATE_EXTENTS_TO_FILE; both files must be a whole number of clusters long).
function Copy-Extents([string] $Source, [string] $Destination) {
  if (-not ('Cwb.BlockClone' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Cwb {
  public static class BlockClone {
    [StructLayout(LayoutKind.Sequential)]
    struct DuplicateExtentsData { public IntPtr FileHandle; public long SourceFileOffset; public long TargetFileOffset; public long ByteCount; }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref DuplicateExtentsData input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);
    public static void Run(string source, string destination) {
      using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
      using (var to = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) {
        if (from.Length != to.Length) throw new InvalidOperationException("the files differ in length");
        var data = new DuplicateExtentsData { FileHandle = from.SafeFileHandle.DangerousGetHandle(), ByteCount = from.Length };
        int returned;
        if (!DeviceIoControl(to.SafeFileHandle, 0x00098344, ref data, Marshal.SizeOf(typeof(DuplicateExtentsData)), IntPtr.Zero, 0, out returned, IntPtr.Zero))
          throw new Win32Exception(Marshal.GetLastWin32Error());
      }
    }
  }
}
'@
  }
  [Cwb.BlockClone]::Run($Source, $Destination)
}
