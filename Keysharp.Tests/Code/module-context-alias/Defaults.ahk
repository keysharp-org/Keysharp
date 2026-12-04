#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
RootDefault(Value := A_FileModule) => Value

#Module __Main
FileModuleBuiltinDefault(Value := A_FileModule) {
    #Import AHK { A_FileModule }
    return Value
}
