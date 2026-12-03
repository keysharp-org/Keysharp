#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>

#CSharp
public static object InstallNativeResolver()
{
    System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(
        System.Reflection.Assembly.GetExecutingAssembly(),
        (LibraryName, Owner, SearchPath) => System.IntPtr.Zero);
    return 1L;
}
#EndCSharp

AssertEq(InstallNativeResolver(), 1, A_LineNumber)
FileAppend "pass", "*"
