#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
#NoTrayIcon
#Include <assert>

buf := Buffer(100, 0)
ret := NumPut("int", 1, buf)
b1 := NumGet(buf, 0, "int")

AssertEq(b1, 1, A_LineNumber)

AssertEq(buf.Ptr + 4, ret, A_LineNumber)

ret := NumPut("int", -1, buf)
b1 := NumGet(buf, 0, "int")

AssertEq(b1, -1, A_LineNumber)
	
AssertEq(buf.Ptr + 4, ret, A_LineNumber)

ret := NumPut("uint", 0xFFFFFFFF, buf)
b1 := NumGet(buf, 0, "uint")

AssertEq(b1, 0xFFFFFFFF, A_LineNumber)
	
AssertEq(buf.Ptr + 4, ret, A_LineNumber)

ret := NumPut("char", 123, buf)
b1 := NumGet(buf, 0, "char")

AssertEq(b1, 123, A_LineNumber)

AssertEq(buf.Ptr + 1, ret, A_LineNumber)

ret := NumPut("char", -123, buf)
b1 := NumGet(buf, 0, "char")

AssertEq(b1, -123, A_LineNumber)

AssertEq(buf.Ptr + 1, ret, A_LineNumber)

ret := NumPut("uchar", 255, buf)
b1 := NumGet(buf, 0, "uchar")

AssertEq(b1, 255, A_LineNumber)
	
AssertEq(buf.Ptr + 1, ret, A_LineNumber)

ret := NumPut("uchar", 256, buf)
b1 := NumGet(buf, 0, "uchar")

AssertEq(b1, 0, A_LineNumber)

AssertEq(buf.Ptr + 1, ret, A_LineNumber)

ret := NumPut("short", 10000, buf)
b1 := NumGet(buf, 0, "short")

AssertEq(b1, 10000, A_LineNumber)
	
AssertEq(buf.Ptr + 2, ret, A_LineNumber)

ret := NumPut("short", -10000, buf)
b1 := NumGet(buf, 0, "short")

AssertEq(b1, -10000, A_LineNumber)
	
AssertEq(buf.Ptr + 2, ret, A_LineNumber)

ret := NumPut("ushort", 50000, buf)
b1 := NumGet(buf, 0, "ushort")

AssertEq(b1, 50000, A_LineNumber)
	
AssertEq(buf.Ptr + 2, ret, A_LineNumber)

ret := NumPut("ushort", 65536, buf)
b1 := NumGet(buf, 0, "ushort")

AssertEq(b1, 0, A_LineNumber)
	
AssertEq(buf.Ptr + 2, ret, A_LineNumber)

ret := NumPut("int64", 0xFFFFFFFFFFFFFFFF, buf)
b1 := NumGet(buf, 0, "int64")

AssertEq(b1, -1, A_LineNumber)
	
AssertEq(buf.Ptr + 8, ret, A_LineNumber)

ret := NumPut("double", 1.2345, buf)
b1 := NumGet(buf, 0, "double")

AssertEq(b1, 1.2345, A_LineNumber)
	
AssertEq(buf.Ptr + 8, ret, A_LineNumber)

ret := NumPut("double", -1.2345, buf)
b1 := NumGet(buf, 0, "double")

AssertEq(b1, -1.2345, A_LineNumber)
	
AssertEq(buf.Ptr + 8, ret, A_LineNumber)

ret := NumPut("float", 1.2345, buf)
b1 := NumGet(buf, 0, "float")

AssertEq(b1, 1.2345000505447388, A_LineNumber)
	
AssertEq(buf.Ptr + 4, ret, A_LineNumber)

ret :=NumPut("float", -1.2345, buf)
b1 := NumGet(buf, 0, "float")

AssertEq(b1, -1.2345000505447388, A_LineNumber)
	
AssertEq(buf.Ptr + 4, ret, A_LineNumber)

NumPut("char", 1, buf)
NumPut("char", 2, buf, 1)
NumPut("char", 3, buf, 2)
NumPut("char", 4, buf, 3)

b1 := NumGet(buf, 0, "uint")

AssertEq(b1, 0x04030201, A_LineNumber)
	
AssertEq(buf.Ptr + 4, ret, A_LineNumber)

ret := NumPut("int", 1234, "short", 10000, "double", 1.2345, buf)
b1 := NumGet(buf, 0, "int")

AssertEq(b1, 1234, A_LineNumber)
	
AssertEq(buf.Ptr + 14, ret, A_LineNumber)

b1 := NumGet(buf, 4, "short")

AssertEq(b1, 10000, A_LineNumber)

b1 := NumGet(buf, 6, "double")

AssertEq(b1, 1.2345, A_LineNumber)

ret := NumPut("int", 0, buf)

AssertEq(buf.Ptr + 4, ret, A_LineNumber)

ret := NumPut("int", 0x01020304, buf, 2)
b1 := NumGet(buf, 0, "int")

AssertEq(b1, 0x03040000, A_LineNumber)
	
AssertEq(buf.Ptr + 6, ret, A_LineNumber)

buf := Buffer(4, 0)
ret := NumPut("int", 123, buf)
val := false

AssertEq(buf.Ptr + 4, ret, A_LineNumber)

try
{
	NumPut("int", 123, buf, 2)
}
catch
{
	val := true
}

AssertEq(val, true, A_LineNumber)

buf := Buffer(100, 0)
ret := NumPut("ptr", buf.Ptr, buf)

b1 := NumGet(buf, 0, "ptr")

AssertEq(b1, buf.Ptr, A_LineNumber)

b1 := NumGet(buf, 0, "uptr")

AssertEq(b1, buf.Ptr, A_LineNumber)

b1 := NumGet(buf, 0, "int64")

AssertEq(b1, buf.Ptr, A_LineNumber)

; A numeric type's single '*' suffix keeps its width and reads the stored value directly.
AssertEq(NumGet(buf, "pTr*"), buf.Ptr, A_LineNumber)
AssertEq(NumGet(buf, 0, "uPtR*"), buf.Ptr, A_LineNumber)
for numericMemoryType in ["Int", "UInt", "Int64", "UInt64", "Short", "UShort", "Char", "UChar", "Float", "Double", "Ptr", "UPtr"] {
	NumPut(numericMemoryType, 123, buf, 1)
	AssertEq(NumGet(buf, 1, numericMemoryType "*"), 123, A_LineNumber)
}
Throws(() => NumGet(Buffer(3, 0), "Int*"), A_LineNumber, IndexError)
Throws(() => NumGet(4, "Ptr*"), A_LineNumber, IndexError)
Throws(() => NumGet({}, "Ptr*"), A_LineNumber, TypeError)
for invalidMemoryTag in ["bogus*", "Str*", "Ptr**", "IntP", "Ptrgarbage"]
	Throws(() => NumGet(buf, invalidMemoryTag), A_LineNumber, ValueError)
Throws(() => NumPut("Ptr*", 1, buf), A_LineNumber, ValueError)

NumPut("uint", 5000000000, buf)
ret := NumGet(buf, "uint")

AssertEq(ret, 705032704, A_LineNumber)

; A type which does not name a number is rejected rather than silently reading or writing the wrong bytes.
Throws(() => NumGet(buf, 0, "bogus"), A_LineNumber, ValueError)
Throws(() => NumGet(buf, 0, ""), A_LineNumber, ValueError)
Throws(() => NumGet(buf, 0, "str"), A_LineNumber, ValueError)
Throws(() => NumPut("bogus", 1, buf), A_LineNumber, ValueError)
Throws(() => NumPut("str", 1, buf), A_LineNumber, ValueError)

; Pairs are written as they are read, so the ones before a rejected type have already landed.
NumPut("int64", 0, buf)
try NumPut("int", 1, "bogus", 2, buf)
AssertEq(NumGet(buf, 0, "int64"), 1, A_LineNumber)

; A value which does not name a number is rejected rather than written as a zero.
Throws(() => NumPut("int", "abc", buf), A_LineNumber, ValueError)
Throws(() => NumPut("int", {}, buf), A_LineNumber, ValueError)
Throws(() => NumPut("double", "abc", buf), A_LineNumber, ValueError)
; ...but a numeric string still is one, and a pointer type still takes an object carrying an address.
NumPut("int64", 0, buf)
NumPut("int", "42", buf)
AssertEq(NumGet(buf, 0, "int"), 42, A_LineNumber)
NumPut("ptr", buf, buf)
AssertEq(NumGet(buf, 0, "ptr"), buf.Ptr, A_LineNumber)

; An offset far past the buffer is caught. It used to be truncated to 32 bits, which came back negative
; and slipped through the bounds check into memory 2 GB away.
Throws(() => NumPut("int", 1, buf, 0x80000000), A_LineNumber, IndexError)
Throws(() => NumGet(buf, 0x80000000, "int"), A_LineNumber, IndexError)
Throws(() => NumPut("int", 1, buf, 0x7FFFFFFFFFFF), A_LineNumber, IndexError)

; Adding the type's width must not wrap a large offset past an object's bound.
Throws(() => NumGet(buf, 0x7FFFFFFFFFFFFFFF, "int"), A_LineNumber, IndexError)
Throws(() => NumPut("int", 1, buf, 0x7FFFFFFFFFFFFFFF), A_LineNumber, IndexError)
Throws(() => NumGet({Ptr: buf.Ptr, Size: 0}, 0x7FFFFFFFFFFFFFFF, "int"), A_LineNumber, IndexError)

; A negative offset is allowed when its effective address remains valid.
NumPut("int", 42, buf)
AssertEq(NumGet(buf.Ptr + 4, -4, "int"), 42, A_LineNumber)
NumPut("int", 43, {Ptr: buf.Ptr + 4, Size: 4}, -4)
AssertEq(NumGet(buf, 0, "int"), 43, A_LineNumber)

; The first 64KB of the address space is never mapped, so an address in it is a mistake rather than
; something to dereference.
Throws(() => NumGet(4, "int"), A_LineNumber, IndexError)
Throws(() => NumPut("int", 1, 4), A_LineNumber, IndexError)
Throws(() => NumGet(65536, -65536, "int"), A_LineNumber, IndexError)
Throws(() => NumPut("int", 1, 65536, -65536), A_LineNumber, IndexError)

; An object's Size bounds the access even when it is 0.
sized := {Ptr: buf.Ptr, Size: 0}
Throws(() => NumGet(sized, 0, "int"), A_LineNumber, IndexError)
Throws(() => NumPut("int", 1, sized), A_LineNumber, IndexError)

; A numeric type class names the same type as its string. A pointer to one reads its target's kind of number at pointer
; size, and any other class is not a number type. [v2.1-alpha.34+]
classBuf := Buffer(16, 0)
AssertEq(NumPut(Int8, 1, UInt16, 515, classBuf), classBuf.Ptr + 3, A_LineNumber)
AssertEq(NumGet(classBuf, 1, UInt16), 515, A_LineNumber)
NumPut(Int32, -5, classBuf)
AssertEq(NumGet(classBuf, UInt32), 4294967291, A_LineNumber)
AssertEq(NumGet(classBuf, Int32), -5, A_LineNumber)
NumPut(Float64, 1.5, classBuf, 8)
AssertEq(NumGet(classBuf, 8, Float64), 1.5, A_LineNumber)
AssertEq(NumGet(classBuf, 8, Int64.Ptr), NumGet(classBuf, 8, "ptr"), A_LineNumber)
if A_PtrSize = 8
	AssertEq(NumGet(classBuf, 8, Float32.Ptr), 1.5, A_LineNumber)
Throws(() => NumGet(classBuf, Struct), A_LineNumber, ValueError)
Throws(() => NumPut(Struct, 1, classBuf), A_LineNumber, ValueError)

; A type is a name or numeric class; object conversion hooks do not supply type names.
typeStringCalls := []
memoryTypeObject := {}
DefineProp(memoryTypeObject, "ToString", {Call: (this) => (typeStringCalls.Push(1), "Int")})
for invalidMemoryType in [Int32.Prototype, {}, memoryTypeObject] {
	Throws(() => NumGet(classBuf, invalidMemoryType), A_LineNumber, ValueError)
	Throws(() => NumPut(invalidMemoryType, 1, classBuf), A_LineNumber, ValueError)
}
NumPut("Int", 123, classBuf)
memoryTypeErrors := []
continueMemoryTypeError := (error, mode) => (memoryTypeErrors.Push(Type(error)), -1)
OnError(continueMemoryTypeError)
invalidRead := NumGet(classBuf, memoryTypeObject)
NumPut(memoryTypeObject, 456, classBuf)
OnError(continueMemoryTypeError, 0)
AssertEq(invalidRead ?? "", "", A_LineNumber)
AssertEq(NumGet(classBuf, "Int"), 123, A_LineNumber)
AssertEq(memoryTypeErrors.Length, 2, A_LineNumber)
for memoryTypeError in memoryTypeErrors
	AssertEq(memoryTypeError, "ValueError", A_LineNumber)
AssertEq(typeStringCalls.Length, 0, A_LineNumber)

; Rejecting an open subclass as a numeric type leaves its field definitions open.
openNumber := Class(Int32)
Throws(() => NumGet(classBuf, openNumber), A_LineNumber, ValueError)
Throws(() => NumPut(openNumber, 1, classBuf), A_LineNumber, ValueError)
DefineProp(openNumber.Prototype, "Extra", {Type: Int32})
AssertEq(ObjGetDataSize(openNumber.Prototype), 8, A_LineNumber)
closedNumber := Class(Int32)
closedNumber()
Throws(() => NumGet(classBuf, closedNumber), A_LineNumber, ValueError)
Throws(() => NumPut(closedNumber, 1, classBuf), A_LineNumber, ValueError)

FileAppend "pass", "*"
