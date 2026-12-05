#NoTrayIcon
#SingleInstance Off
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#Import __Main as Main
#Import AHK as Builtins
#Import AHK { A_ThisModule as CurrentModule, A_FileModule as SourceModule }
#Import Ks { Await }
#Import "module-context/Library.ahk" as Library
#Import ContextOwner
#Import ContextOwner:Nested
#Include <assert>
#Include "module-context/Included.ahk"

#Startup CheckPendingContext()
CheckPendingContext() {
    for PendingIdentity in [[A_ThisModule, A_FileModule], [CurrentModule, SourceModule],
        [Builtins.A_ThisModule, Builtins.A_FileModule], [%"A_ThisModule"%, %"A_FileModule"%],
        Main.LibraryMainContext(), Builtins.LibraryAhkContext(),
        [Library.InlineModule, Library.InlineFileModule],
        [Main.LibraryMainInlineModule, Main.LibraryMainInlineProperty],
        [Builtins.LibraryAhkInlineModule, Builtins.LibraryAhkInlineProperty]] {
        if Module.HasStarted(PendingIdentity[1]) || Module.HasStarted(PendingIdentity[2])
            throw Error("A module context read started a pending body")
    }
    if Library.BodyRuns() != 0
        throw Error("A module context read ran the file module's body")
}

AssertEq(A_ThisModule, Main, A_LineNumber)
AssertEq(A_FileModule, Main, A_LineNumber)
AssertEq(Library.BodyRuns(), 1, A_LineNumber)
AssertEq(CurrentModule, Main, A_LineNumber)
AssertEq(SourceModule, Main, A_LineNumber)
AssertEq(Builtins.A_ThisModule, Main, A_LineNumber)
AssertEq(Builtins.A_FileModule, Main, A_LineNumber)
AssertEq(%"A_ThisModule"%, Main, A_LineNumber)
AssertEq(%"A_FileModule"%, Main, A_LineNumber)
AssertEq(IncludedContext()[1], Main, A_LineNumber)
AssertEq(IncludedContext()[2], Main, A_LineNumber)
AssertEq(Library.Read()[1], Library, A_LineNumber)
AssertEq(Library.Read()[2], Library, A_LineNumber)
AssertEq(Library.Qualified()[1], Library, A_LineNumber)
AssertEq(Library.Qualified()[2], Library, A_LineNumber)
AssertEq(Library.Aliased(), Library, A_LineNumber)
AssertEq(Library.Dynamic(), Library, A_LineNumber)
AssertEq(Library.IncludedContext()[1], Library, A_LineNumber)
AssertEq(Library.IncludedContext()[2], Library, A_LineNumber)
AssertEq(Library.Shape.Read()[1], Library, A_LineNumber)
AssertEq(Library.Shape.Read()[2], Library, A_LineNumber)
AssertEq(Library.InlineSource(), Library, A_LineNumber)
AssertEq(Library.ShadowedSite(1), Library, A_LineNumber)
Pair := [Library.InlineModule, CurrentModule, Library.InlineFileModule, SourceModule]
AssertEq(Pair[1], Library, A_LineNumber)
AssertEq(Pair[2], Main, A_LineNumber)
AssertEq(Pair[3], Library, A_LineNumber)
AssertEq(Pair[4], Main, A_LineNumber)
Callback := ContextOwner.Callback()
AssertEq(Callback()[1], ContextOwner, A_LineNumber)
AssertEq(Callback()[2], Main, A_LineNumber)
AssertEq(Nested.Read()[1], Nested, A_LineNumber)
AssertEq(Nested.Read()[2], Main, A_LineNumber)
AssertEq(Main.LibraryMainContext()[1], Main, A_LineNumber)
AssertEq(Main.LibraryMainContext()[2], Library, A_LineNumber)
AssertEq(Main.LibraryMainInlineContext(), Library, A_LineNumber)
AssertEq(Main.LibraryMainInlineBlock(), Library, A_LineNumber)
Pair := [Main.LibraryMainInlineProperty, Builtins.A_FileModule]
AssertEq(Pair[1], Library, A_LineNumber)
AssertEq(Pair[2], Main, A_LineNumber)
Pair := [Main.LibraryMainInlineAccessor, SourceModule]
AssertEq(Pair[1], Library, A_LineNumber)
AssertEq(Pair[2], Main, A_LineNumber)
AssertEq(Main.LibraryMainInlineBodyAccessor, Library, A_LineNumber)
AssertEq(Main.LibraryMainInlineModule, Main, A_LineNumber)
Main.LibraryMainInlineSet := 1
AssertEq(Main.SavedInlineSource, Library, A_LineNumber)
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
AssertEq(Builtins.LibraryAhkContext()[1], Builtins, A_LineNumber)
AssertEq(Builtins.LibraryAhkContext()[2], Library, A_LineNumber)
AssertEq(Builtins.LibraryAhkAliased(), Library, A_LineNumber)
AssertEq(Builtins.LibraryAhkInlineContext(), Library, A_LineNumber)
AssertEq(Builtins.LibraryAhkInlineProperty, Library, A_LineNumber)
Pair := [Builtins.LibraryAhkInlineModule, CurrentModule, Builtins.LibraryAhkInlineProperty, SourceModule]
AssertEq(Pair[1], Builtins, A_LineNumber)
AssertEq(Pair[2], Main, A_LineNumber)
AssertEq(Pair[3], Library, A_LineNumber)
AssertEq(Pair[4], Main, A_LineNumber)
AssertEq(A_ThisModule, Main, A_LineNumber)
AssertEq(A_FileModule, Main, A_LineNumber)
FileAppend "pass", "*"

#CSharp
public static object DirectMethodContext()
{
    LibraryMainInlineBlock();
    return Keysharp.Builtins.Accessors.A_FileModule;
}
public static object DirectGetterContext()
{
    _ = LibraryMainInlineProperty;
    return Keysharp.Builtins.Accessors.A_FileModule;
}
public static object DirectSetterContext()
{
    LibraryMainInlineSet = null;
    return Keysharp.Builtins.Accessors.A_FileModule;
}
public static object DirectIteratorContext()
{
    foreach (var item in LibraryMainInlineIterator()) { }
    return Keysharp.Builtins.Accessors.A_FileModule;
}
#EndCSharp

#Module ContextOwner
Callback() => () => [A_ThisModule, A_FileModule]

#Module ContextOwner:Nested
Read() => [A_ThisModule, A_FileModule]
