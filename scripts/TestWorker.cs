using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Keysharp
{
	public sealed class TestWorker : IDisposable
	{
		private SafeFileHandle job;
		private bool stopped;
		public Process Process { get; private set; }

		// The bootstrap cannot start children before it belongs to the job, and exits on EOF if its owner dies first.
		private const string Bootstrap = @"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ([Console]::ReadLine() -ne 'start') { exit 1 }
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = $env:KEYSHARP_TEST_EXECUTABLE
$start.Arguments = $env:KEYSHARP_TEST_ARGUMENTS
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
# Redirecting stdin also explicitly inherits stdout and stderr without a console.
$start.RedirectStandardInput = $true
$start.EnvironmentVariables.Remove('KEYSHARP_TEST_EXECUTABLE')
$start.EnvironmentVariables.Remove('KEYSHARP_TEST_ARGUMENTS')
$process = [Diagnostics.Process]::Start($start)
$process.StandardInput.Close()
try {
    $process.WaitForExit()
    exit $process.ExitCode
}
finally { $process.Dispose() }
";

		public TestWorker(ProcessStartInfo start, string shell)
		{
			bool started = false, assigned = false;
			job = CreateJobObject(IntPtr.Zero, null);
			try
			{
				if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
				var limits = new ExtendedLimits();
				limits.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
				if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(ExtendedLimits))))
					throw new Win32Exception(Marshal.GetLastWin32Error());

				start.EnvironmentVariables["KEYSHARP_TEST_EXECUTABLE"] = start.FileName;
				start.EnvironmentVariables["KEYSHARP_TEST_ARGUMENTS"] = start.Arguments;
				start.FileName = shell;
				start.Arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand "
					+ Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap));
				start.RedirectStandardInput = true;
				Process = new Process { StartInfo = start };
				started = Process.Start();
				if (!started) throw new InvalidOperationException("The test worker did not start.");
				if (!AssignProcessToJobObject(job, Process.Handle))
					throw new Win32Exception(Marshal.GetLastWin32Error());
				assigned = true;
				Process.StandardInput.WriteLine("start");
				Process.StandardInput.Close();
			}
			catch
			{
				try
				{
					if (started)
					{
						if (assigned) Stop();
						else
						{
							Process.StandardInput.Close();
							if (!Process.WaitForExit(10000))
							{
								Process.Kill();
								if (!Process.WaitForExit(10000))
									throw new TimeoutException("The unassigned test worker did not stop.");
							}
						}
					}
				}
				finally
				{
					job.Dispose();
					if (Process != null) Process.Dispose();
				}
				throw;
			}
		}

		public void Stop()
		{
			if (stopped) return;
			if (!TerminateJobObject(job, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
			var timer = Stopwatch.StartNew();
			while (true)
			{
				AccountingInformation information;
				if (!QueryInformationJobObject(job, 1, out information, Marshal.SizeOf(typeof(AccountingInformation)), IntPtr.Zero))
					throw new Win32Exception(Marshal.GetLastWin32Error());
				if (information.ActiveProcesses == 0)
				{
					stopped = true;
					return;
				}
				if (timer.ElapsedMilliseconds >= 10000)
					throw new TimeoutException("The test worker's job still has running processes.");
				Thread.Sleep(10);
			}
		}

		public void Dispose()
		{
			Stop();
			job.Dispose();
			Process.Dispose();
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct BasicLimits
		{
			public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
			public uint LimitFlags;
			public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
			public uint ActiveProcessLimit;
			public UIntPtr Affinity;
			public uint PriorityClass, SchedulingClass;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct IoCounters
		{
			public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
			public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct ExtendedLimits
		{
			public BasicLimits BasicLimitInformation;
			public IoCounters IoInfo;
			public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct AccountingInformation
		{
			public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
			public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, int size);
		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
			out AccountingInformation information, int size, IntPtr returnedLength);
	}
}
