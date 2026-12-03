using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Keysharp.Components.Scripting;
using Keysharp.Parsing.Syntax;
using Keysharp.Runtime;
using Keysharp.Internals.Input.Keyboard;
using Keysharp.Internals.Input.Mouse;
using Keysharp.Internals.Interop;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class Lowerer
	{

		// Requirements must run before DHHR manifests static hooks. Gather every top-level declaration so one
		// runtime call can batch scopes across the main script and imported modules.
		private void PrescanCapabilityRequirements(List<Stmt> body)
		{
			var errorStdOutBefore = _errorStdOutActive;

			foreach (var statement in body)
				if (statement is DirectiveStmt directive)
				{
					if (directive.Name.Equals("ErrorStdOut", System.StringComparison.OrdinalIgnoreCase))
						errorStdOutBefore = true;
					else if (TryGetCapabilityRequirement(directive, out _)
						&& _capabilityRequirementsSeen.Add(directive))
					{
						if (_capabilityRequirementsSeen.Count == 1)
							_capabilityErrorStdOut = errorStdOutBefore;
					}
				}
		}

		// The module whose top level declares each requirement owns it, so the unit holding the module carries it.
		private void AssignCapabilityRequirements(ModuleInfo module)
		{
			foreach (var statement in module.Body)
				if (statement is DirectiveStmt directive && _capabilityRequirementsSeen.Contains(directive)
					&& TryGetCapabilityRequirement(directive, out var capabilities))
				{
					if (!_moduleCapabilities.TryGetValue(module.CodeName, out var own))
						_moduleCapabilities.Add(module.CodeName, own = []);
					own.Add(capabilities);
				}
		}

		// Gathers the program's `#Package [*i] <id> [version]` directives into one package set (see the _packages field
		// for why they cannot be resolved one at a time) and validates each. Validation belongs here rather than at
		// runtime so a malformed provider/id/version is a compile error before provider resolution begins.
		private void PrescanPackageDirectives(List<Stmt> body)
		{
			var active = _errorStdOutActive;
			// Finding it walks the whole body, which only a module with a package needs.
			long? firstErrorStdOut = null;

			foreach (var s in body)
			{
				if (s is not DirectiveStmt d || !StringComparer.OrdinalIgnoreCase.Equals(d.Name, "Package"))
					continue;

				ActivateErrorStdOutBefore(firstErrorStdOut ??= FirstErrorStdOut(body), Order(d));

				var args = (d.Args ?? "").Trim();

				if (!_packagesSeen.Add(d))   // the multi-module path rescans __Main, whose body the first scan already covered
					continue;

				var parts = args.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries);
				// `*i` marks the package optional: an unavailable one is skipped instead of stopping the script.
				var optional = parts.Length != 0 && parts[0].Equals("*i", System.StringComparison.OrdinalIgnoreCase);

				if (optional)
					parts = parts.Skip(1).ToArray();

				if (parts.Length == 0)
				{
					Diag($"{NodeAnchor(d)}#Package: expected a package name (e.g. `#Package Newtonsoft.Json 13.0.3`)");
					continue;
				}

				var qualifiedId = parts[0].Trim('"', '\'');
				var provider = "nuget";
				var colon = qualifiedId.IndexOf(':');

				if (colon >= 0)
				{
					provider = qualifiedId[..colon];
					qualifiedId = qualifiedId[(colon + 1)..];
				}

				if (!Keysharp.Internals.Os.PackageProviderRegistry.IsValidProviderName(provider))
				{
					Diag($"{NodeAnchor(d)}#Package: '{provider}' is not a valid package provider name");
					continue;
				}

				var id = qualifiedId;
				// Everything after the name is the version expression. It is joined rather than limited to one token
				// because a bounded form takes two (`>=13.0 <14`), exactly as `#Requires` writes them.
				var version = string.Join(" ", parts.Skip(1)).Trim('"', '\'');

				string range;

				if (!Keysharp.Internals.Os.PackageProviderRegistry.TryGet(provider, out var packageProvider, out var providerError))
				{
					// An optional package may name an optional provider installation. Its grammar cannot be
					// normalized while that provider is absent, but the compile-time resolver will drop the
					// whole optional request and emit the ordinary optional-package warning.
					if (optional)
						range = version;
					else
					{
						Diag($"{NodeAnchor(d)}#Package: {providerError}");
						continue;
					}
				}
				else if (!packageProvider.IsValidPackageId(id))
				{
					Diag($"{NodeAnchor(d)}#Package: '{id}' is not a valid package name for provider '{provider}'");
					continue;
				}
				// Translated at compile time so a bad version is a compile error, and so the runtime cache key is
				// canonical (two spellings of the same range share one resolved set).
				else if (!packageProvider.TryNormalizeVersion(version, out range, out var verr))
				{
					Diag($"{NodeAnchor(d)}#Package: {verr} for package '{id}'");
					continue;
				}

				version = range;

				// The same package twice is harmless if identical; conflicting versions are not, since the resolver
				// would have to unify them and the script author almost certainly did not mean it.
				var dup = _packages.FindIndex(p => p.Provider.Equals(provider, System.StringComparison.OrdinalIgnoreCase)
												  && p.Id.Equals(id, System.StringComparison.OrdinalIgnoreCase));

				if (dup >= 0)
				{
					if (!_packages[dup].Version.Equals(version, System.StringComparison.OrdinalIgnoreCase))
						Diag($"{NodeAnchor(d)}#Package: package '{id}' is requested twice with different versions ('{_packages[dup].Version}' and '{version}')");
					else if (!optional)
						_packages[dup] = _packages[dup] with { Optional = false };   // one required mention makes it required

					continue;
				}

				_packages.Add(new Keysharp.Internals.Os.PackageResolver.PackageRef(id, version, optional, provider));
			}

			_errorStdOutActive = active;
		}

		/// <summary>
		/// Every `#Package` the program declared, for the compiler to resolve at BUILD time (see
		/// CompilerHelper.ResolvePackages). Exposed rather than emitted, because what the script wrote is a
		/// constraint and what it resolves to is the answer — and the answer belongs in the built artifact.
		/// </summary>
		public IReadOnlyList<Keysharp.Internals.Os.PackageResolver.PackageRef> Packages => _packages;
	}
}
