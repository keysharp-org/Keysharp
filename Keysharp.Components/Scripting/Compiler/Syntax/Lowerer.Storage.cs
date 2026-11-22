using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;
using Keysharp.Internals.ExtensionMethods;

namespace Keysharp.Compilation.Syntax
{
	internal sealed partial class ModuleLowerer
	{
		private int _boxCounter;
		private static readonly TypeSyntax BoxType = Ty("Keysharp.Builtins.VarRef");
		private static ExpressionSyntax NewBox(ExpressionSyntax value) =>
			SyntaxFactory.ObjectCreationExpression(BoxType).WithArgumentList(
				SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(Arg(value))));

		private sealed class LocalStorage
		{
			public string Box;
			private ExpressionSyntax value, boxedValue;
			public ExpressionSyntax Read(ModuleLowerer lowerer, string name) => Box != null
				? boxedValue ??= Member(Id(Box), "__Value")
				: value ??= lowerer.Unsettled(Id(NameMangler.Local(name)), () => Box != null, _ => Member(Id(Box), "__Value"));
		}

		private LocalStorage Storage(ScopeVar variable) => variable.Owner.Variables.GetOrAdd(variable.Key);
		private ExpressionSyntax LocalValue(ScopeVar variable) => Storage(variable).Read(this, variable.Key);
		private ScopeVar Receiver() => _scope.Find("this") is { Storage: not VarStorage.None } parameter
			? parameter : new("this", VarStorage.Local, _scope.Root);

		private ExpressionSyntax LocalBox(ScopeVar variable)
		{
			var storage = Storage(variable);
			storage.Box ??= "KS_box" + ++_boxCounter;
			return Id(storage.Box);
		}

		private StatementSyntax DeclareVariable(FunctionScope scope, string name, ExpressionSyntax value)
		{
			var variable = scope.Find(name);
			var storage = Storage(variable);
			if (storage.Box != null)
				return LocalDeclVar(storage.Box, NewBox(value));
			var declaration = LocalDecl(ObjType, NameMangler.Local(variable.Key), value);
			return Unsettled(declaration, () => storage.Box != null, node => LocalDeclVar(storage.Box,
				NewBox(((LocalDeclarationStatementSyntax)node).Declaration.Variables[0].Initializer.Value)));
		}

		private static void InitializeParameters(List<StatementSyntax> body, IEnumerable<ScopeVar> parameters)
		{
			foreach (var parameter in parameters)
				if (parameter.Owner.Variables.TryGetValue(parameter.Key, out var storage) && storage.Box != null)
					body.Insert(0, LocalDeclVar(storage.Box, NewBox(Id(NameMangler.Local(parameter.Key)))));
		}

		private static ExpressionSyntax LifetimeRoot(ScopeVar variable) =>
			Id(variable.Owner.Variables.GetValueOrDefault(variable.Key)?.Box ?? NameMangler.Local(variable.Key));
	}
}
