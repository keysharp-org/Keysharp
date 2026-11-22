#if LINUX
namespace Keysharp.Internals.Os
{
	/// <summary>Finds the native libraries Keysharp ships where the Linux loader's own search does not look.</summary>
	internal static class NativeDependencyLoader
	{
#pragma warning disable CA2255 // Register native resolution before a platform service imports a library.
		[ModuleInitializer]
#pragma warning restore CA2255
		public static void Initialize() => NativeLibrary.SetDllImportResolver(typeof(NativeDependencyLoader).Assembly,
			(libName, asm, path) => Resolve(libName, asm, path, searchSystem: true));

		// An ALC fallback follows the system search; repeating it here would re-enter the same resolving event.
		internal static nint ResolveNativeFallback(string libName, Assembly asm) => Resolve(libName, asm, null, searchSystem: false);

		private static nint Resolve(string libName, Assembly asm, DllImportSearchPath? path, bool searchSystem)
		{
			if (libName is not ("libkeysharp-input.so.1" or "libkeysharp-desktop.so.1"))
				return 0;

			// The loader's own search goes first so that LD_LIBRARY_PATH, or a copy beside the executable,
			// still wins; NixOS keeps its system libraries where that search never looks.
			if (searchSystem && NativeLibrary.TryLoad(libName, asm, path, out var searchedLibrary))
				return searchedLibrary;

			return NativeLibrary.TryLoad(Path.Combine("/run/current-system/sw/lib", libName), out var systemProfileLibrary)
				? systemProfileLibrary : 0;
		}
	}
}
#endif
