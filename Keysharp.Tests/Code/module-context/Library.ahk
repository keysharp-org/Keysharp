#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import AHK as Builtins
#Import AHK { A_FileModule as SourceModule }
#Include "Included.ahk"

BodyRuns(true)
BodyRuns(Increment := false) {
    static Count := 0
    if Increment
        Count += 1
    return Count
}

Read() => [A_ThisModule, A_FileModule]
Qualified() => [Builtins.A_ThisModule, Builtins.A_FileModule]
Aliased() => SourceModule
Dynamic() => %"A_FileModule"%
class Shape {
    static Read() => [A_ThisModule, A_FileModule]
}
#CSharp
public static object InlineSource() => Keysharp.Builtins.Accessors.A_FileModule;
public static object ShadowedSite(object KS_Sites) => Keysharp.Builtins.Accessors.A_FileModule;
public static object InlineModule => Keysharp.Builtins.Accessors.A_ThisModule;
public static object InlineFileModule => Keysharp.Builtins.Accessors.A_FileModule;
#EndCSharp

#Module __Main
LibraryMainContext() => [A_ThisModule, A_FileModule]
#CSharp
using System.Threading.Tasks;
using NoValueTask = System.Threading.Tasks.Task;
using NoResultValueTask = System.Threading.Tasks.ValueTask;
public static object LibraryMainInlineContext() => Keysharp.Builtins.Accessors.A_FileModule;
public static object LibraryMainInlineBlock() { return Keysharp.Builtins.Accessors.A_FileModule; }
public static object LibraryMainInlineProperty => Keysharp.Builtins.Accessors.A_FileModule;
public static object LibraryMainInlineAccessor { get => Keysharp.Builtins.Accessors.A_FileModule; }
public static object LibraryMainInlineBodyAccessor { get { return Keysharp.Builtins.Accessors.A_FileModule; } }
public static object LibraryMainInlineModule => Keysharp.Builtins.Accessors.A_ThisModule;
public static object SavedInlineSource;
public static object SavedInlineModule;
public static object LibraryMainInlineSet { set { SavedInlineSource = Keysharp.Builtins.Accessors.A_FileModule; SavedInlineModule = Keysharp.Builtins.Accessors.A_ThisModule; } }
public static void LibraryMainInlineVoid() => System.GC.KeepAlive(null);
public static object LibraryMainInlineThrow() => throw new System.InvalidOperationException("context-inline");
public static async Task LibraryMainInlineTask() => await Task.CompletedTask;
public static async NoValueTask LibraryMainInlineAliasedTask() => await Task.CompletedTask;
public static IEnumerable<object> LibraryMainInlineIterator() { yield return Keysharp.Builtins.Accessors.A_FileModule; }
public static long ArrowRuns;
private static Task ArrowStep() { ArrowRuns++; return Task.CompletedTask; }
public static async Task LibraryMainInlineUnawaitedTask() => ArrowStep();
public static async NoValueTask LibraryMainInlineUnawaitedAliasedTask() => ArrowStep();
[PublicHiddenFromUser]
public class ValueTaskArrows : Keysharp.Builtins.KeysharpObject
{
    public static async ValueTask Run() => ArrowStep();
    public static async NoResultValueTask RunAliased() => ArrowStep();
}
public static async Task LibraryMainInlineValueTaskArrows()
{
    await ValueTaskArrows.Run();
    await ValueTaskArrows.RunAliased();
}
#EndCSharp

#Module AHK
#Import AHK { A_FileModule as SourceModule }
LibraryAhkContext() => [A_ThisModule, A_FileModule]
LibraryAhkAliased() => SourceModule
#CSharp
public static object LibraryAhkInlineContext() => Keysharp.Builtins.Accessors.A_FileModule;
public static object LibraryAhkInlineProperty => Keysharp.Builtins.Accessors.A_FileModule;
public static object LibraryAhkInlineModule => Keysharp.Builtins.Accessors.A_ThisModule;
#EndCSharp
