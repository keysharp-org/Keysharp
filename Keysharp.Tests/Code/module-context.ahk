#NoTrayIcon
#SingleInstance Off
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import __Main as Main
#Import AHK as Builtins
#Import AHK { A_ThisModule as CurrentModule }
#Import Ks { Await }
#Import "module-context/Library.ahk" as Library
#Import ContextOwner
#Import ContextOwner:Nested
#Include <assert>
#Include "module-context/Included.ahk"

#Startup CheckPendingContext()
CheckPendingContext() {
    for PendingIdentity in [A_ThisModule, CurrentModule, Builtins.A_ThisModule, %"A_ThisModule"%,
        Main.LibraryMainContext(), Builtins.LibraryAhkContext(), Library.InlineModule,
        Main.LibraryMainInlineModule, Builtins.LibraryAhkInlineModule] {
        if Module.HasStarted(PendingIdentity)
            throw Error("A module context read started a pending body")
    }
    if Library.BodyRuns() != 0
        throw Error("A module context read ran the library's body")
}

AssertEq(A_ThisModule, Main, A_LineNumber)
AssertEq(Library.BodyRuns(), 1, A_LineNumber)
AssertEq(CurrentModule, Main, A_LineNumber)
AssertEq(Builtins.A_ThisModule, Main, A_LineNumber)
AssertEq(%"A_ThisModule"%, Main, A_LineNumber)
AssertEq(IncludedContext(), Main, A_LineNumber)
AssertEq(Library.Read(), Library, A_LineNumber)
AssertEq(Library.Qualified(), Library, A_LineNumber)
AssertEq(Library.Aliased(), Library, A_LineNumber)
AssertEq(Library.Dynamic(), Library, A_LineNumber)
AssertEq(Library.IncludedContext(), Library, A_LineNumber)
AssertEq(Library.Shape.Read(), Library, A_LineNumber)
AssertEq(Library.ShadowedSite(1), Library, A_LineNumber)
Pair := [Library.InlineModule, CurrentModule]
AssertEq(Pair[1], Library, A_LineNumber)
AssertEq(Pair[2], Main, A_LineNumber)
Callback := ContextOwner.Callback()
AssertEq(Callback(), ContextOwner, A_LineNumber)
AssertEq(Nested.Read(), Nested, A_LineNumber)
AssertEq(Main.LibraryMainContext(), Main, A_LineNumber)
AssertEq(Main.LibraryMainInlineBlock(), Main, A_LineNumber)
AssertEq(Main.LibraryMainInlineImportSibling().Value, 7, A_LineNumber)
AssertEq(Main.LibraryMainInlineProperty, Main, A_LineNumber)
AssertEq(Main.LibraryMainInlineAccessor, Main, A_LineNumber)
AssertEq(Main.LibraryMainInlineBodyAccessor, Main, A_LineNumber)
AssertEq(Main.LibraryMainInlineModule, Main, A_LineNumber)
Main.LibraryMainInlineSet := 1
AssertEq(Main.SavedInlineModule, Main, A_LineNumber)
AssertEq(Main.DirectMethodContext(), Main, A_LineNumber)
AssertEq(Main.DirectGetterContext(), Main, A_LineNumber)
AssertEq(Main.DirectSetterContext(), Main, A_LineNumber)
AssertEq(Main.DirectIteratorContext(), Main, A_LineNumber)
Main.LibraryMainInlineVoid()
Throws(() => Main.LibraryMainInlineThrow(), A_LineNumber, Error)
Await(Main.LibraryMainInlineTask())
Await(Main.LibraryMainInlineAliasedTask())
AssertEq(Await(Main.LibraryMainInlineUnawaitedTask()), "", A_LineNumber)
AssertEq(Await(Main.LibraryMainInlineUnawaitedAliasedTask()), "", A_LineNumber)
AssertEq(Await(Main.LibraryMainInlineValueTaskArrows()), "", A_LineNumber)
AssertEq(Main.ArrowRuns, 4, A_LineNumber)
AssertEq(Builtins.LibraryAhkContext(), Builtins, A_LineNumber)
AssertEq(Builtins.LibraryAhkAliased(), Builtins, A_LineNumber)
AssertEq(Builtins.LibraryAhkInlineProperty, Builtins, A_LineNumber)
Pair := [Builtins.LibraryAhkInlineModule, CurrentModule]
AssertEq(Pair[1], Builtins, A_LineNumber)
AssertEq(Pair[2], Main, A_LineNumber)
AssertEq(A_ThisModule, Main, A_LineNumber)
FileAppend "pass", "*"

#CSharp
public static object DirectMethodContext()
{
    LibraryMainInlineBlock();
    return Keysharp.Builtins.Accessors.A_ThisModule;
}
public static object DirectGetterContext()
{
    _ = LibraryMainInlineProperty;
    return Keysharp.Builtins.Accessors.A_ThisModule;
}
public static object DirectSetterContext()
{
    LibraryMainInlineSet = null;
    return Keysharp.Builtins.Accessors.A_ThisModule;
}
public static object DirectIteratorContext()
{
    foreach (var item in LibraryMainInlineIterator()) { }
    return Keysharp.Builtins.Accessors.A_ThisModule;
}
#EndCSharp

#Module ContextOwner
Callback() => () => A_ThisModule

#Module ContextOwner:Nested
Read() => A_ThisModule
