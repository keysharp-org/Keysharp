#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut

#Import Ks:DotNet
#Include <assert>
; Test 1: Basic number formatting.
s := Format("{1}", 123)
AssertEq(s, "123", A_LineNumber)

AssertEq(Format("{1}", 123.456), "123.456", A_LineNumber)

; Test 2: Zero padding with field width.
s := Format("{1:08d}", 123)
AssertEq(s, "00000123", A_LineNumber)

; Test 3: Plus sign flag for positive numbers.
s := Format("{1:+d}", 123)
AssertEq(s, "+123", A_LineNumber)

; Test 4: Plus sign flag with a negative number.
s := Format("{1:+d}", -123)
AssertEq(s, "-123", A_LineNumber)

; Test 5: Hexadecimal conversion (lower-case).
s := Format("{1:x}", 255)
AssertEq(s, "ff", A_LineNumber)

; Test 6: Alternate hexadecimal with prefix.
s := Format("{1:#x}", 255)
AssertEq(s, "0xff", A_LineNumber)

; Test 7: String conversion.
s := Format("{1}", "Hello")
AssertEq(s, "Hello", A_LineNumber)

; Test 8: Literal braces.
s := Format("{{}}")
AssertEq(s, "{}", A_LineNumber)

; Test 9: Omitted index (using next input values).
s := Format("{} {}", 1, 2)
AssertEq(s, "1 2", A_LineNumber)
; An omitted index follows the previous placeholder, even an explicit one.
AssertEq(Format("{2} {}", "a", "b", "c"), "b c", A_LineNumber)

; Test 10: Custom uppercase transformation.
s := Format("{1:U}", "test")
AssertEq(s, "TEST", A_LineNumber)

; Test 11: Title case transformation.
s := Format("{1:T}", "hello world")
AssertEq(s, "Hello World", A_LineNumber)

; Test 12: Left alignment (padding to 10 characters).
s := Format("{1:-10}", 123)
AssertEq(s, "123       ", A_LineNumber)

; Test 13: Floating�point formatting with precision.
s := Format("{1:.2f}", 1.2345)
AssertEq(s, "1.23", A_LineNumber)

; Test 14: String precision (maximum number of characters).
s := Format("{1:.3s}", "abcdef")
AssertEq(s, "abc", A_LineNumber)

; Test 15: Signed hexadecimal double-precision floating-point value.
s := Format("{:a}", 255)
AssertEq(s, "0x1.fe00000000000p+7", A_LineNumber)

s := Format("{:A}", 255)
AssertEq(s, "0X1.FE00000000000P+7", A_LineNumber)

; Test 16: Memory address in hexadecimal digits.
s := Format("{:p}", 255)
AssertEq(s, "00000000000000FF", A_LineNumber)

AssertEq(DotNet.Format("{1}", 123), "123", A_LineNumber)

; Test 15: Signed hexadecimal double-precision floating-point value.
s := Format("{:a}", 255)
AssertEq(s, "0x1.fe00000000000p+7", A_LineNumber)
	
AssertEq(StrLen(DotNet.Format("{1}", 123.456)), 7, A_LineNumber)

; Test 16: Memory address in hexadecimal digits.
s := Format("{:p}", 255)
AssertEq(s, "00000000000000FF", A_LineNumber)

; Test 17: the sign-free conversions format a negative value as its two-s complement, the way AHK does,
; so a handle or pointer with its high bit set (an HWND, an HDC) keeps all 64 bits.
AssertEq(Format("{:X}", -1), "FFFFFFFFFFFFFFFF", A_LineNumber)

AssertEq(Format("{:x}", -1), "ffffffffffffffff", A_LineNumber)

AssertEq(Format("{:X}", -255), "FFFFFFFFFFFFFF01", A_LineNumber)

AssertEq(Format("{:X}", -2147483648), "FFFFFFFF80000000", A_LineNumber)

AssertEq(Format("{:o}", -1), "1777777777777777777777", A_LineNumber)

AssertEq(Format("{:u}", -1), "18446744073709551615", A_LineNumber)

; A positive value is unaffected.
AssertEq(Format("{:X}", 805379114), "30011C2A", A_LineNumber)

AssertEq(Format("{:p}", -1), "FFFFFFFFFFFFFFFF", A_LineNumber)

; A numeric string is converted the same way a number is.
AssertEq(Format("{:X}", "-1"), "FFFFFFFFFFFFFFFF", A_LineNumber)

AssertEq(Format("{:X}", "255"), "FF", A_LineNumber)

; The signed decimal conversion covers the full Int64 range.
AssertEq(Format("{:d}", -9223372036854775808), "-9223372036854775808", A_LineNumber)

; Integer precision overrides zero padding. Alternate octal always keeps a leading zero.
AssertEq(Format("[{:.0d}][{:.0u}][{:#.0x}][{:#.0o}]", 0, 0, 0, 0), "[][][][0]", A_LineNumber)
AssertEq(Format("{:08.3d}|{:#08x}|{:#.3o}|{:#.4o}", 12, 123, 67, 7), "     012|0x00007b|0103|0007", A_LineNumber)

; Floating conversions use printf precision, exponent width, prefixes and alternate form.
AssertEq(Format("{:f}|{:g}|{:.0g}|{:e}", 1.234567891, 1234567.89, 123.45, 1000.0), "1.234568|1.23457e+06|1e+02|1.000000e+03", A_LineNumber)
AssertEq(Format("{:+010.2f}|{:010.2f}|{:+.0f}", 12.3, -12.3, -0.0), "+000012.30|-000012.30|-0", A_LineNumber)
AssertEq(Format("{:#g}|{:#g}|{:#.0f}", 0.0, 123.4, 3.0), "0.00000|123.400|3.", A_LineNumber)
AssertEq(Format("{:+010.1a}|{:#.0A}|{:10.0a}", 1.3, 1.0, 7.0), "+0x01.5p+0|0X1.P+0|    0x2p+2", A_LineNumber)
AssertEq(Format("{:.0a}|{:.1a}|{:.1a}", 1.5, 1.03125, 1.09375), "0x2p+0|0x1.0p+0|0x1.2p+0", A_LineNumber)

specialFloat := Buffer(8)
NumPut("Int64", 0x7FF0000000000000, specialFloat)
AssertEq(Format("{:+08f}", NumGet(specialFloat, "Double")), "    +inf", A_LineNumber)
NumPut("Int64", 0xFFF8000000000000, specialFloat)
AssertEq(Format("{:A}", NumGet(specialFloat, "Double")), "-NAN(IND)", A_LineNumber)

; Test 18: a numeric conversion requires a number, and says so instead of formatting a substitute.
Throws(() => Format("{:X}", "abc"), A_LineNumber, TypeError)

Throws(() => Format("{:d}", "abc"), A_LineNumber, TypeError)

Throws(() => Format("{:f}", "abc"), A_LineNumber, TypeError)

; The string conversion still takes anything.
AssertEq(Format("{:s}", "abc"), "abc", A_LineNumber)

AssertEq(Format("{1}", "abc"), "abc", A_LineNumber)

; T title-cases as StrTitle does: only whitespace starts a word.
AssertEq(Format("{:T}", "hello-world ALL"), "Hello-world All", A_LineNumber)

; Test 19: Ks:DotNet holds the .NET flavour, which is string.Format() with 1-based indexes.
AssertEq(DotNet.Format("{1,5}|{2:D3}", "a", 7), "    a|007", A_LineNumber)
; A format string .NET rejects raises an error a script can catch, which names the string.
Throws(() => DotNet.Format("{5}", 1), A_LineNumber, ValueError)
try
	DotNet.Format("{5}", 1)
catch as formatError
	AssertEq(formatError.Extra, "{5}", A_LineNumber)

; A named import replaces the global Format in the scope holding it, and nowhere else.
FormatImported(Text, Value) {
	#Import Ks:DotNet { Format }
	return Format(Text, Value)
}
FormatGlobal(Text, Value) => Format(Text, Value)
AssertEq(FormatImported("{1,3}", 7), "  7", A_LineNumber)
AssertEq(FormatGlobal("{1:03d}", 7), "007", A_LineNumber)

; A wildcard supplies no name a global built-in has, so the global Format stays.
FormatWildcard(Text, Value) {
	#Import Ks:DotNet { * }
	return Format(Text, Value)
}
AssertEq(FormatWildcard("{1:03d}", 7), "007", A_LineNumber)

; An incomplete specifier stays literal, including when it ends after flags, width or precision.
for incompleteFormat in ["{1:", "{1:+", "{1:08", "{1:.2", "before {1:"]
	AssertEq(Format(incompleteFormat, 7), incompleteFormat, A_LineNumber)

; Flags, width and precision occupy at most 46 characters, as in AutoHotkey v2.1-alpha.39.
formatFlags := ""
Loop 46
	formatFlags .= "+"
AssertEq(Format("{1:" formatFlags "d}", 7), "+7", A_LineNumber)
for formatType in ["d", "f", "s"] {
	overlongFormat := "{1:" formatFlags "+" formatType "}"
	AssertEq(Format(overlongFormat, 7), overlongFormat, A_LineNumber)
}
AssertEq(Format(overlongFormat "|{}", 7), overlongFormat "|7", A_LineNumber)

FileAppend "pass", "*"
