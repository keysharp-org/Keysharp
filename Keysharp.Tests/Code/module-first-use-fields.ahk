#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#SingleInstance Off
#Include <assert>
#Import ReadData as ReadModule
#Import ReadData { Value as ReadValue }
#Import WriteData as WriteModule
#Import WriteData { Value as WriteValue }
#Import FunctionData as FunctionModule
#Import FunctionData { Ping as ImportedPing }
#Import DefaultData as DefaultModule
#Import DefaultData { Value as DefaultValue }
#Import ReferenceData as ReferenceModule
#Import ReferenceData { Value as ReferenceValue }

Log := ""
ReferenceTouched := false
Reference := &ReferenceValue
AssertEq(ReferenceTouched, true, A_LineNumber)
AssertEq(Reference, &ReferenceModule.Value, A_LineNumber)
AssertEq(Reference.__Value, 71, A_LineNumber)
Assert(IsSet(ReadValue), A_LineNumber)
AssertEq(ReadValue, 11, A_LineNumber)
AssertEq(Log, "read,", A_LineNumber)

WriteValue := 42
AssertEq(WriteValue, 42, A_LineNumber)
WriteValue += 1
AssertEq(++WriteValue, 44, A_LineNumber)
SetThroughRef(&WriteValue)
AssertEq(WriteValue, 45, A_LineNumber)
AssertEq(Log, "read,write,", A_LineNumber)

Callback := ImportedPing
AssertEq(Log, "read,write,function,", A_LineNumber)
AssertEq(Callback(), "ready", A_LineNumber)
AssertEq(FunctionModule.Ping(), "ready", A_LineNumber)
AssertEq(Log, "read,write,function,", A_LineNumber)

AssertEq(Defaulted(), 61, A_LineNumber)
AssertEq(Log, "read,write,function,default,", A_LineNumber)
FileAppend("pass", "*")

SetThroughRef(&Value) => Value += 1
Defaulted(Value := DefaultValue) => Value

#Module ReadData
#Import __Main as Main
Main.Log .= "read,"
Value := 11

#Module WriteData
#Import __Main as Main
Main.Log .= "write,"
Value := 1

#Module FunctionData
#Import __Main as Main
Main.Log .= "function,"
Ready := "ready"
Ping() => Ready

#Module DefaultData
#Import __Main as Main
Main.Log .= "default,"
Value := 61

#Module ReferenceData
#Import __Main as Main
Main.ReferenceTouched := true
Value := 71
