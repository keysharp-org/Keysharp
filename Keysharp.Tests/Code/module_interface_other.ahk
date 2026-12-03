#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut

; The module module_interface_lib imports and re-exports from, for CompiledModuleInterfaceTests.

OtherValue := 1
Other() => "other"
WildOnly() => "wild"
_OtherPrivate() => "private"

class OtherBase {
	Tag() => "other-base"
}

#CSharp
public static long NativeCount = 3;

public static object NativeCall(object first, params object[] rest) => first;

public class NativeKind : Keysharp.Builtins.Any
{
	[Keysharp.Runtime.Static]
	public static object Tag(object @this) => "native";
	public static object Receiver(object @this, object argument) => argument;
	public object Plain(object argument) => argument;
	public object Data { get; set; }
	public object this[object index] { get => index; set { } }
	public class Nested : NativeKind { }
}
#EndCSharp
