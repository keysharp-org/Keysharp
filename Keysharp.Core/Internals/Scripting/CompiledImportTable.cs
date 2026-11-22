using Keysharp.Runtime;

namespace Keysharp.Internals.Scripting;

/// <summary>
/// A module's import table: the names its scope has from imports, each with the member it binds. It is made from binding
/// when the program is linked, so it is no part of the module's code, and is decoded when the module's names are first
/// needed.
/// </summary>
internal static class CompiledImportTable
{
	internal readonly record struct Entry(string Name, Type Owner, string Member, ModuleBindingKind Kind);

	/// <summary>The table of <paramref name="module"/>'s imported names, or null when it has none.</summary>
	internal static byte[] Write(CompiledModuleInterface module)
	{
		var imported = module.Names.Where(name => name.Provenance is CompiledNameProvenance.Imported or CompiledNameProvenance.Wildcard).ToArray();
		if (imported.Length == 0)
			return null;

		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write7BitEncodedInt(imported.Length);

			foreach (var name in imported)
			{
				writer.Write(name.Name);
				writer.Write((byte)Enum.Parse<ModuleBindingKind>(name.Storage));

				if (name.Target.External is { } external)
				{
					writer.Write(true);
					writer.Write(external.TypeName + ", " + external.AssemblyName);
					writer.Write(external.MemberName ?? "");
				}
				else
				{
					var target = name.Target.Script;
					var owner = target.UnitSlot == -1 ? -1 : target.UnitSlot >= 0 ? target.UnitSlot
						: throw new InvalidOperationException($"The import '{name.Name}' binds a module outside its unit's dependencies.");
					writer.Write(false);
					writer.Write7BitEncodedInt(owner + 1);
					writer.Write7BitEncodedInt(target.ModuleSlot);
					writer.Write(target.TypePath);
					writer.Write(target.MemberName ?? "");
				}
			}
		}
		return stream.ToArray();
	}

	/// <summary>
	/// Decodes a table. <paramref name="module"/> gives the type of a module by its instance, -1 for the table's own or a
	/// dependency slot, and its slot there.
	/// </summary>
	internal static Entry[] Read(byte[] table, Func<int, int, Type> module)
	{
		using var reader = new BinaryReader(new MemoryStream(table, writable: false), Encoding.UTF8);
		var entries = new Entry[reader.Read7BitEncodedInt()];

		for (var i = 0; i < entries.Length; i++)
		{
			var name = reader.ReadString();
			var kind = (ModuleBindingKind)reader.ReadByte();
			Type owner;

			if (reader.ReadBoolean())
				owner = Type.GetType(reader.ReadString(), throwOnError: true);
			else
			{
				var unit = reader.Read7BitEncodedInt() - 1;
				owner = module(unit, reader.Read7BitEncodedInt());

				if (reader.ReadString() is { Length: > 0 } path)
					owner = owner.Assembly.GetType(owner.FullName + "+" + path, throwOnError: true);
			}

			var member = reader.ReadString();
			entries[i] = new(name, owner, member.Length == 0 ? null : member, kind);
		}
		return entries;
	}
}
