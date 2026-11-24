using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Keysharp.Parsing.Syntax;

namespace Keysharp.Compilation.Syntax
{
	/// <summary>
	/// Lowers one unit, a file with its #Includes, as a function of bytes: its modules' token streams and its surface.
	/// It parses the streams again and decodes the surface, so it holds no syntax of the front end, no other file and no
	/// state of the request. A cache's key is the build and these bytes.
	/// </summary>
	internal static class UnitLowering
	{
		/// <param name="streams">Each module's token stream, in the surface's order of the unit's modules.</param>
		/// <param name="surface">The unit's encoded <see cref="UnitSurface"/>.</param>
		internal static LoweredUnit Lower(IReadOnlyList<byte[]> streams, byte[] surface)
		{
			var view = new SurfaceView(UnitSurface.Decode(surface));
			if (streams.Count != view.Surface.Own.Length)
				throw new InvalidOperationException("A unit's token streams don't match its surface.");

			var modules = new LoweredModule[streams.Count];
			var scopes = new Dictionary<int, CodeScope>();
			for (var index = 0; index < streams.Count; index++)
			{
				var top = view.TopOf(index);
				if (!scopes.TryGetValue(top, out var scope))
					scopes.Add(top, scope = new CodeScope());
				List<StreamStatement> statements;
				using (var reader = new BinaryReader(new MemoryStream(streams[index], writable: false), Encoding.UTF8))
				{
					statements = Parser.ParseTokenStream(reader, view.Surface.Own[index].StatementModes);
					if (reader.BaseStream.Position != reader.BaseStream.Length)
						throw new InvalidDataException("A token stream has trailing bytes.");
				}
				using (LoweringSyntax.UseScope(scope))
					modules[index] = new ModuleLowerer(view, index, statements, scope).Lower();
			}
			return new(modules, scopes);
		}

		/// <summary>A module's position-free token hash.</summary>
		internal static string TokenHash(byte[] stream) => Convert.ToHexString(SHA256.HashData(stream));
	}

	/// <summary>A decoded surface with its lookups, which all of a unit's modules share.</summary>
	internal sealed class SurfaceView
	{
		public readonly UnitSurface Surface;
		private readonly Dictionary<int, Dictionary<string, SurfaceName>> tables = [];
		private readonly Dictionary<int, IReadOnlyList<string>> exports = [];
		// For each source the unit reaches only by { * } imports, the names each module importing it so decides first.
		private readonly Dictionary<int, HashSet<string>[]> importers = [];
		private readonly HashSet<string> vocabulary;
		private readonly HashSet<string> ahkBound;

		public SurfaceView(UnitSurface surface)
		{
			Surface = surface;
			var decided = new Dictionary<int, HashSet<string>>();
			foreach (var table in surface.Tables)
			{
				var names = new Dictionary<string, SurfaceName>(table.Names.Length, StringComparer.OrdinalIgnoreCase);
				foreach (var name in table.Names) names.Add(name.Name, name);
				tables.Add(table.Module, names);
				if (!table.Exports.IsDefault) exports.Add(table.Module, table.Exports);
				if (!table.Importers.IsDefault)
					importers.Add(table.Module, [.. table.Importers.Select(module => decided.TryGetValue(module, out var known) ? known
						: decided[module] = surface.Own[module].DecidedNames())]);
			}
			vocabulary = new(surface.Vocabulary, StringComparer.OrdinalIgnoreCase);
			ahkBound = new(surface.AhkNames, StringComparer.OrdinalIgnoreCase);
		}

		public IReadOnlyCollection<string> Vocabulary => vocabulary;

		public int TopOf(int module) => ModuleLowerer.TopModuleNumber(Surface.Modules[module].Path);

		/// <summary>What a source binds under a name of the unit's vocabulary, or null when it has none.</summary>
		public SurfaceName Find(int module, string name)
		{
			if (Lookup(module, name) is { } found) return found;
			// A source reached only by { * } imports has entries only for the names they supply.
			if (importers.ContainsKey(module))
				throw new InvalidOperationException($"Lowering looked up '{name}' in module {Surface.Modules[module].Path}, which the unit reaches only by {{ * }} imports.");
			return null;
		}

		/// <summary>Whether a <c>{ * }</c> import of a source supplies a name of the unit's vocabulary.</summary>
		public bool Supplies(int module, string name)
		{
			if (Lookup(module, name) is { } found) return found.WildcardSupplies;
			if (importers.TryGetValue(module, out var decided) && decided.All(names => SurfaceOwnModule.DecidesFirst(names, name)))
				throw new InvalidOperationException($"Lowering asked whether module {Surface.Modules[module].Path} supplies '{name}', which each module importing it decides first.");
			return false;
		}

		private SurfaceName Lookup(int module, string name)
		{
			if (!tables.TryGetValue(module, out var table))
				throw new InvalidOperationException($"The surface has no table for module {Surface.Modules[module].Path}.");
			if (table.TryGetValue(name, out var found)) return found;
			RequireMentioned(name);
			return null;
		}

		/// <summary>The names a <c>{ * }</c> import of a module supplies, which only code that lists names may ask.</summary>
		public IReadOnlyList<string> Exports(int module) => exports.TryGetValue(module, out var names) ? names
			: throw new InvalidOperationException($"The surface doesn't list the exports of module {Surface.Modules[module].Path}.");

		public bool IsBoundInAhk(string name)
		{
			if (ahkBound.Contains(name)) return true;
			if (Surface.Ahk >= 0) RequireMentioned(name);
			return false;
		}

		// A name lowering looks up and the surface can't answer is an omission of the surface's, which must not become
		// code that a key doesn't cover.
		public void RequireMentioned(string name)
		{
			if (!vocabulary.Contains(name))
				throw new InvalidOperationException($"Lowering looked up '{name}', which is not in the unit's surface.");
		}
	}
}
