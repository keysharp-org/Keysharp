namespace Keysharp.Tests;

[Category("Internal"), Category("Curated")]
public class DaemonTrustTests
{
#if WINDOWS
	[Test]
	public void IntegrityAndProcessOwnership()
	{
		using var identity = WindowsIdentity.GetCurrent();
		var level = CompileDaemonSecurity.GetIntegrityLevel(identity.AccessToken);
		Assert.That(level, Is.Not.Null);
		Assert.That(CompileDaemonSecurity.IntegrityLevel, Is.EqualTo(level));
		Assert.That(CompileDaemonClient.IsPermitted, Is.EqualTo(level <= CompileDaemonSecurity.MediumIntegrity));
		using var self = Process.GetCurrentProcess();
		Assert.IsTrue(CompileDaemonSecurity.IsOwnUserAtOrBelow(self.Handle, level));
		Assert.IsFalse(CompileDaemonSecurity.IsOwnUserAtOrBelow(self.Handle, level - 1));
		Assert.IsFalse(CompileDaemonSecurity.IsOwnUserAtOrBelow(self.Handle, null));
		Assert.IsFalse(CompileDaemonSecurity.IsOwnUserAtOrBelow(0, level));
		Assert.IsTrue(CompileDaemonSecurity.IsOwnUserAtOrAbove(self.Handle, level));
		Assert.IsFalse(CompileDaemonSecurity.IsOwnUserAtOrAbove(self.Handle, level + 1));
		Assert.IsFalse(CompileDaemonSecurity.IsOwnUserAtOrAbove(self.Handle, null));
		Assert.IsFalse(CompileDaemonSecurity.IsOwnUserAtOrAbove(0, level));
	}

	[Test]
	public void RecordOwnerComesFromHandle()
	{
		var path = Path.Combine(Path.GetTempPath(), "ks-record-" + Guid.NewGuid().ToString("N"));
		try
		{
			CompileDaemonSecurity.ReplaceAtOwnLevel(path, "record");
			using (var own = File.OpenHandle(path))
			{
				Assert.IsTrue(CompileDaemonSecurity.IsOwnFile(own));
				Assert.That(CompileDaemonSecurity.GetLabelLevel(own), Is.Not.Null);
			}
			using (var system = File.OpenHandle(Path.Combine(Environment.SystemDirectory, "kernel32.dll")))
				Assert.IsFalse(CompileDaemonSecurity.IsOwnFile(system));
			using var invalid = new Microsoft.Win32.SafeHandles.SafeFileHandle(0, false);
			Assert.IsFalse(CompileDaemonSecurity.IsOwnFile(invalid));
			Assert.That(CompileDaemonSecurity.GetLabelLevel(invalid), Is.Null);
		}
		finally { File.Delete(path); }
	}
#else
	[Test]
	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	public void RecordRefusesLinksAndNonFiles()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ks-record-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		try
		{
			var path = Path.Combine(directory, "record");
			CompileDaemonSecurity.ReplaceRecord(path, "record");
			using (var own = CompileDaemonSecurity.OpenRecord(path)) Assert.That(own, Is.Not.Null);
			using (var folder = CompileDaemonSecurity.OpenRecord(directory)) Assert.That(folder, Is.Null);
			using (var missing = CompileDaemonSecurity.OpenRecord(Path.Combine(directory, "missing"))) Assert.That(missing, Is.Null);
			var link = Path.Combine(directory, "link");
			File.CreateSymbolicLink(link, path);
			using (var linked = CompileDaemonSecurity.OpenRecord(link)) Assert.That(linked, Is.Null);
			Assert.IsTrue(CompileDaemonSecurity.IsPrivateFolder(directory));
			Assert.IsTrue(CompileDaemonSecurity.IsOwnProcess(Environment.ProcessId));
			Assert.IsFalse(CompileDaemonSecurity.IsOwnProcess(int.MaxValue));
		}
		finally { Directory.Delete(directory, true); }
	}

	[Test]
	public void DaemonAndScriptsSharePrivateFolder()
	{
		var folder = Path.GetDirectoryName(ScriptEndpoint.PathFor(1));
		Assert.That(CompileDaemonProtocol.RuntimeDirectory, Is.EqualTo(folder));
		Assert.That(Path.GetDirectoryName(CompileDaemonProtocol.LockFile), Is.EqualTo(folder));
		Assert.That(Path.GetDirectoryName(CompileDaemonProtocol.CreatePipeName("test")), Is.EqualTo(folder));
	}
#endif
}
