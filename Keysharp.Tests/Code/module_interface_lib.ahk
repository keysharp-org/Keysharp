#NoTrayIcon
#ErrorStdOut
#Warn All, StdOut

; A library whose compiled interface CompiledModuleInterfaceTests read. Describing it must not run anything,
; so SideEffect leaves a file behind if a default is ever evaluated.

#Import "module_interface_other" { Other as RenamedOther, OtherValue as LiveValue, OtherBase }
#Import Export "module_interface_other" { Other as ReOther, OtherValue as ExportedValue }
#Import Export "module_interface_other" { * }
#Import "module_interface_other" as OtherModule
#Import Export AHK { StrLen as Length }

global DeclaredUnset
Counter := 0
_Hidden := 1

SideEffect() {
	FileAppend("ran", A_LineFile "\..\module_interface_side_effect.txt")
	return 1
}

Sum(first, second := SideEffect(), &total?, rest*) {
	total := first + second
	return total
}

Pick(name, value := 2) => value

class Shape {
	__New(width, height := 1) {
		this.width := width, this.height := height
	}

	Area() => this.width * this.height

	static Make(size) => Shape(size, size)

	Scale[factor := 1] {
		get => this.width * factor
		set => this.width := value
	}

	class Corner {
		Tag() => "corner"
	}
}

class Square extends Shape {
	static Call(size) => Shape.Make(size)
}

class Marker extends Shape.Corner {
}

class Linked extends OtherBase {
}

class Failure extends Error {
}

class Echo {
	Echo(argument) => argument
	Nested(argument) => argument
	class Nested {
	}
}

class VariadicProperty {
	__Item[keys*] {
		get => keys.Length
		set => value
	}
}

class Mixed extends Shape {
	Source(argument) => argument
	#CSharp
	public static object Added(object @this, object argument) => argument;
	[Keysharp.Runtime.Static]
	public static object staticget_Extra(object @this) => 42L;
	public class InlineNested : Keysharp.Builtins.Any { }
	#EndCSharp
}
