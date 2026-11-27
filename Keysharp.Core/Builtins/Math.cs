namespace Keysharp.Builtins
{
	public partial class Ks
	{
		/// <summary>
		/// Returns the angle whose tangent is the y/x number.
		/// </summary>
		/// <param name="y">A number representing the Y value.</param>
		/// <param name="x">A number representing the X value.</param>
		/// <returns>An angle, θ, measured in radians, such that -(y/x)/2 ≤ θ ≤ (y/x)/2.</returns>
		public static object ATan2(object y, object x) => y.CoerceDouble(out var yd) && x.CoerceDouble(out var xd) ? Math.Atan2(yd, xd) : DefaultObject;

		/// <summary>
		/// Returns the hyperbolic cosine of the specified angle.
		/// </summary>
		/// <param name="number">An angle, measured in radians.</param>
		/// <returns>The hyperbolic cosine of <paramref name="number"/>.</returns>
		public static object Cosh(object number) => number.CoerceDouble(out var n) ? Math.Cosh(n) : DefaultObject;

		/// <summary>
		/// Reinitializes the random number generator for the current thread with the specified numerical seed.
		/// </summary>
		/// <param name="integer">The numerical seed to create the random number generator with.</param>
		public static object RandomSeed(object integer)
		{
			if (!integer.CoerceInt(out var seed))
				return DefaultObject;

			Script.TheScript.Threads.CurrentThread.RandomGenerator = new Random(seed);
			return DefaultObject;
		}

		/// <summary>
		/// Returns the hyperbolic sine of the specified angle.
		/// </summary>
		/// <param name="number">An angle, measured in radians.</param>
		/// <returns>The hyperbolic sine of <paramref name="number"/>.</returns>
		public static object Sinh(object number) => number.CoerceDouble(out var n) ? Math.Sinh(n) : DefaultObject;

		/// <summary>
		/// Returns the hyperbolic tangent of the specified angle.
		/// </summary>
		/// <param name="number">An angle, measured in radians.</param>
		/// <returns>The hyperbolic tangent of <paramref name="number"/>.</returns>
		public static object Tanh(object number) => number.CoerceDouble(out var n) ? Math.Tanh(n) : DefaultObject;
	}

	/// <summary>
	/// Public interface for math-related functions.
	/// Most functions here do not take variadic parameters so they can run as fast as possible.
	/// Numeric arguments use CoerceDouble, which handles doubles directly before parsing other values.
	/// </summary>
	public static class Maths
	{
		/// <summary>
		/// Internal helper to get a random number generator for the current thread.
		/// </summary>
		private static Random RandomGenerator => Script.TheScript.Threads.CurrentThread.RandomGenerator;

		/// <summary>
		/// Returns the absolute value of a number.
		/// </summary>
		/// <param name="number">Any number.</param>
		/// <returns>The magnitude of <paramref name="n"/>.</returns>
		public static object Abs(object number)
		{
			number = Number.staticCall(null, number);
			// The minimum integer has no positive counterpart and stays as it is, as in AutoHotkey.
			if (number is long ll)
				return ll < 0 ? unchecked(-ll) : ll;
			else if (number is bool bl)
				return bl;
			else if (number is double dd)
				return Math.Abs(dd);
			else
				// Number has already raised a TypeError, which the script continued.
				return number;
		}

		/// <summary>
		/// Returns the angle whose cosine is the specified number.
		/// </summary>
		/// <param name="number">A number representing a cosine, where -1 ≤ <paramref name="n"/> ≤ 1.</param>
		/// <returns>An angle, θ, measured in radians, such that 0 ≤ θ ≤ π.</returns>
		/// <exception cref="ValueError">A <see cref="ValueError"/> exception is thrown if the argument was not between -1 and 1.</exception>
		public static object ACos(object number)
		{
			if (!number.CoerceDouble(out var n))
				return DefaultObject;

			if (n < -1 || n > 1)
				return Errors.InvalidParameterErrorOccurred(1, "ACos", number);

			return Math.Acos(n);
		}

		/// <summary>
		/// Returns the angle whose sine is the specified number.
		/// </summary>
		/// <param name="number">A number representing a sine, where -1 ≤ <paramref name="n"/> ≤ 1.</param>
		/// <returns>An angle, θ, measured in radians, such that -π/2 ≤ θ ≤ π/2.</returns>
		/// <exception cref="ValueError">A <see cref="ValueError"/> exception is thrown if the argument was not between -1 and 1.</exception>
		public static object ASin(object number)
		{
			if (!number.CoerceDouble(out var n))
				return DefaultObject;

			if (n < -1 || n > 1)
				return Errors.InvalidParameterErrorOccurred(1, "ASin", number);

			return Math.Asin(n);
		}

		/// <summary>
		/// Returns the angle whose tangent is the specified number.
		/// </summary>
		/// <param name="number">A number representing a tangent.</param>
		/// <returns>An angle, θ, measured in radians, such that -π/2 ≤ θ ≤ π/2.</returns>
		public static object ATan(object number) => number.CoerceDouble(out var n) ? Math.Atan(n) : DefaultObject;

		/// <summary>
		/// Returns the angle whose tangent is the y/x number.
		/// </summary>
		/// <param name="y">A number representing the Y value.</param>
		/// <param name="x">A number representing the X value.</param>
		/// <returns>An angle, θ, measured in radians, such that -π ≤ θ ≤ π.</returns>
		public static object ATan2(object y, object x) => y.CoerceDouble(out var yd) && x.CoerceDouble(out var xd) ? Math.Atan2(yd, xd) : DefaultObject;

		/// <summary>
		/// Returns the specified number rounded up to the nearest integer.
		/// </summary>
		/// <param name="number">A number.</param>
		/// <returns>The smallest integer greater than or equal to <paramref name="n"/>.</returns>
		public static object Ceil(object number) => number.CoerceDouble(out var n) ? (long)Math.Ceiling(n) : DefaultObject;

		/// <summary>
		/// Returns the cosine of the specified angle.
		/// </summary>
		/// <param name="number">An angle, measured in radians.</param>
		/// <returns>The cosine of <paramref name="n"/>.</returns>
		public static object Cos(object number) => number.CoerceDouble(out var n) ? Math.Cos(n) : DefaultObject;

		/// <summary>
		/// Adds or subtracts time from a date-time value.
		/// </summary>
		/// <param name="dateTime">A date-time stamp in the YYYYMMDDHH24MISS format.</param>
		/// <param name="time">The amount of time to add, as an integer or floating-point number. Specify a negative number to perform subtraction.</param>
		/// <param name="timeUnits">The meaning of the Time parameter. TimeUnits may be one of the following strings (or just the first letter): L (miLliseconds), Seconds, Minutes, Hours or Days.</param>
		/// <returns>The new date-time value as a string of digits in the YYYYMMDDHH24MISS format if timeUnits was not "L",
		/// and the YYYYMMDDHH24MISS.FFF format if timeUnits was "L".</returns>
		public static string DateAdd(object dateTime, object time, object timeUnits)
		{
			if (!dateTime.CoerceString(out var s1) || !time.CoerceDouble(out var t) || !timeUnits.CoerceString(out var units))
				return "";

			var wasMs = s1.Contains('.');

			if (s1.Length == 0)
				s1 = Conversions.ToYYYYMMDDHH24MISSFFF(DateTime.Now);

			var d1 = Conversions.ToDateTime(s1);

			if (d1 == DateTime.MinValue)
				return (string)Errors.ValueErrorOccurred("Parameter #1 of DateAdd is invalid.", dateTime, "");

			try
			{
				if (units.StartsWith("s", StringComparison.OrdinalIgnoreCase))
					d1 = d1.AddSeconds(t);
				else if (units.StartsWith("m", StringComparison.OrdinalIgnoreCase))
					d1 = d1.AddMinutes(t);
				else if (units.StartsWith("h", StringComparison.OrdinalIgnoreCase))
					d1 = d1.AddHours(t);
				else if (units.StartsWith("l", StringComparison.OrdinalIgnoreCase))
				{
					d1 = d1.AddMilliseconds(t);
					wasMs = true;
				}
				else if (units.StartsWith("d", StringComparison.OrdinalIgnoreCase))
					d1 = d1.AddDays(t);
				else
					return (string)Errors.InvalidParameterErrorOccurred(3, nameof(DateAdd), timeUnits, "");
			}
			catch (ArgumentException)
			{
				// AHK returns "" for a result outside the range a date can hold.
				return "";
			}

			return wasMs ? Conversions.ToYYYYMMDDHH24MISSFFF(d1) : Conversions.ToYYYYMMDDHH24MISS(d1);
		}

		/// <summary>
		/// Compares two date-time values and returns the difference.
		/// </summary>
		/// <param name="dateTime1">Date-time stamps in the YYYYMMDDHH24MISS format.<br/>
		/// If either is an empty string, the current local date and time (A_Now) is used.
		/// </param>
		/// <param name="dateTime2">See <paramref name="dateTime1"/>.</param>
		/// <param name="timeUnits">Units to measure the difference in.<br/>
		/// timeUnits may be one of the following strings (or just the first letter): L (miLliseconds), Seconds, Minutes, Hours or Days.
		/// </param>
		/// <returns>The difference between the two timestamps, in the units specified by timeUnits.<br/>
		/// If dateTime1 is earlier than dateTime2, a negative number is returned.
		/// </returns>
		public static object DateDiff(object dateTime1, object dateTime2, object timeUnits)
		{
			if (!dateTime1.CoerceString(out var s1) || !dateTime2.CoerceString(out var s2) || !timeUnits.CoerceString(out var units))
				return DefaultObject;

			if (s1.Length == 0)
				s1 = Conversions.ToYYYYMMDDHH24MISSFFF(DateTime.Now);

			if (s2.Length == 0)
				s2 = Conversions.ToYYYYMMDDHH24MISSFFF(DateTime.Now);

			var d1 = Conversions.ToDateTime(s1);
			var d2 = Conversions.ToDateTime(s2);

			if (d2 == DateTime.MinValue)
				return Errors.ValueErrorOccurred("Parameter #2 of DateDiff is invalid.", dateTime2);

			if (d1 == DateTime.MinValue)
				return Errors.ValueErrorOccurred("Parameter #1 of DateDiff is invalid.", dateTime1);

			var diff = d1 - d2;

			if (units.StartsWith("s", StringComparison.OrdinalIgnoreCase))
				return (long)diff.TotalSeconds;
			else if (units.StartsWith("m", StringComparison.OrdinalIgnoreCase))
				return (long)diff.TotalMinutes;
			else if (units.StartsWith("h", StringComparison.OrdinalIgnoreCase))
				return (long)diff.TotalHours;
			else if (units.StartsWith("l", StringComparison.OrdinalIgnoreCase))
				return (long)diff.TotalMilliseconds;
			else if (units.StartsWith("d", StringComparison.OrdinalIgnoreCase))
				return (long)diff.TotalDays;
			else
				return Errors.InvalidParameterErrorOccurred(3, nameof(DateDiff), timeUnits);
		}

		/// <summary>
		/// Returns <c>e</c> raised to the specified power.
		/// </summary>
		/// <param name="n">A number specifying a power.</param>
		/// <returns>The number <c>e</c> raised to the power <paramref name="n"/>.</returns>
		public static object Exp(object n) => n.CoerceDouble(out var d) ? Math.Exp(d) : DefaultObject;

		/// <summary>
		/// Returns the largest integer less than or equal to the specified double number.
		/// </summary>
		/// <param name="number">A number.</param>
		/// <returns>The largest integer less than or equal to <paramref name="n"/>.</returns>
		public static object Floor(object number) => number.CoerceDouble(out var n) ? (long)Math.Floor(n) : DefaultObject;

		/// <summary>
		/// Returns the natural (base e) logarithm of a specified number.
		/// </summary>
		/// <param name="number">A number whose logarithm is to be found.</param>
		/// <returns>The natural logarithm of <paramref name="n"/> if it's positive, else an exception is thrown.</returns>
		/// <exception cref="ValueError">A <see cref="ValueError"/> exception is thrown if the argument was negative.</exception>
		public static object Ln(object number)
		{
			if (!number.CoerceDouble(out var n))
				return DefaultObject;

			if (n < 0)
				return Errors.InvalidParameterErrorOccurred(1, "Ln", number);

			return Math.Log(n);
		}

		/// <summary>
		/// Returns the logarithm of a specified number in a specified base.
		/// </summary>
		/// <param name="number">A number whose logarithm is to be found.</param>
		/// <param name="base">The base of the logarithm. If unspecified this is <c>10</c>.</param>
		/// <returns>The logarithm of <paramref name="n"/> to base <paramref name="b"/> if n is positive, else an exception is thrown.</returns>
		/// <exception cref="ValueError">A <see cref="ValueError"/> exception is thrown if the argument was negative.</exception>
		public static object Log(object number, object @base = null)
		{
			if (!number.CoerceDouble(out var n))
				return DefaultObject;

			if (n < 0)
				return Errors.InvalidParameterErrorOccurred(1, "Log", number);

			if (@base == null)
				return Math.Log10(n);

			if (!@base.CoerceDouble(out var b))
				return DefaultObject;

			return b == 10 ? Math.Log10(n) : Math.Log(n, b);
		}

		/// <summary>
		/// Returns the greatest of a list of numbers.
		/// </summary>
		/// <param name="obj">The numbers to compare. The numbers in an Array passed here are compared as well.</param>
		/// <returns>The greatest number, as the Integer or Float it was given as.</returns>
		public static object Max(params object[] obj) => MinMax(obj, false);

		/// <summary>
		/// Returns the least of a list of numbers.
		/// </summary>
		/// <param name="obj">The numbers to compare. The numbers in an Array passed here are compared as well.</param>
		/// <returns>The least number, as the Integer or Float it was given as.</returns>
		public static object Min(params object[] obj) => MinMax(obj, true);

		// AHK's BIF_MinMax: the best Integer and the best Float are kept apart and compared at the end, so the result
		// keeps its type, and anything that is not a number is a TypeError.
		private static object MinMax(object[] args, bool isMin)
		{
			long bestInt = 0;
			var bestFloat = 0.0;
			bool haveInt = false, haveFloat = false;

			foreach (var value in args.Flatten(true))
			{
				if (value.TryParseLong(out var l))
				{
					if (!haveInt || (isMin ? l < bestInt : l > bestInt))
						(bestInt, haveInt) = (l, true);
				}
				else if (value is not Any && value.TryParseDouble(out var d, value is not double))
				{
					if (!haveFloat || (isMin ? d < bestFloat : d > bestFloat))
						(bestFloat, haveFloat) = (d, true);
				}
				else
					return Errors.TypeErrorOccurred(value, typeof(double));
			}

			if (!haveInt && !haveFloat)
				return DefaultObject;

			return !haveFloat || (haveInt && (isMin ? bestInt < bestFloat : bestInt > bestFloat)) ? (object)bestInt : bestFloat;
		}

		/// <summary>
		/// Returns the remainder after dividing two numbers.
		/// Throws an exception if divisor is 0.
		/// </summary>
		/// <param name="dividend">The dividend.</param>
		/// <param name="divisor">The divisor.</param>
		/// <returns>The remainder after dividing <paramref name="dividend"/> by <paramref name="divisor"/>.</returns>
		/// <exception cref="ZeroDivisionError">A <see cref="ZeroDivisionError"/> exception is thrown if the divisor == 0.</exception>
		/// <exception cref="TypeError">A <see cref="TypeError"/> exception is thrown if either argument is not numeric.</exception>
		public static object Mod(object dividend, object divisor)
		{
			if (!Script.ParseNumericArgs(dividend, divisor, "Mod", out var firstIsDouble, out var secondIsDouble, out var firstd, out var firstl, out var secondd, out var secondl))
				return DefaultObject;

			if (!firstIsDouble && !secondIsDouble)
			{
				if (secondl == 0L)
					return Errors.ZeroDivisionErrorOccurred("Mod() divisor");

				// long.MinValue % -1 overflows in .NET; the mathematical remainder is 0.
				return secondl == -1L ? 0L : firstl % secondl;
			}

			var divis = secondIsDouble ? secondd : secondl;

			if (divis == 0.0)
				return Errors.ZeroDivisionErrorOccurred("Mod() divisor");

			return (firstIsDouble ? firstd : firstl) % divis;
		}

		/// <summary>
		/// Returns a random number within a specified range.
		/// If both are omitted, the default is 0.0 to 1.0.<br/>
		/// If only one parameter is specified, the other parameter defaults to 0. Otherwise, specify the minimum and maximum number to be generated, in either order.<br/>
		/// For integers, the minimum value and maximum value are both included in the set of possible numbers that may be returned.<br />
		/// The full range of 64-bit integers is supported.<br />
		/// For floating point numbers, the maximum value is generally excluded.
		/// </summary>
		/// <param name="a">The inclusive lower bound of the random number returned. Default: 0.</param>
		/// <param name="b">The exclusive upper bound of the random number returned. Default 1.</param>
		/// <returns>A random number in the range of <c><paramref name="a"/> - <paramref name="b"/></c>,
		/// If either <paramref name="a"/> or <paramref name="b"/> is a floating point number or both are omitted,<br/>
		/// the result will be a floating point number. Otherwise, the result will be an integer.
		/// </returns>
		public static object Random(object a = null, object b = null)
		{
			var r = RandomGenerator;

			if (a is null && b is null)
				return r.NextDouble();

			// As in AHK, a numeric string counts as the number it spells, and an omitted bound is 0.
			if (!TryRandomBound(a, out var aIsDouble, out var ad, out var al)
					|| !TryRandomBound(b, out var bIsDouble, out var bd, out var bl))
				return DefaultObject;

			if (aIsDouble || bIsDouble)
			{
				var mind = aIsDouble ? ad : al;
				var maxd = bIsDouble ? bd : bl;
				return r.NextDouble(Math.Min(mind, maxd), Math.Max(mind, maxd));
			}

			var min = Math.Min(al, bl);
			var max = Math.Max(al, bl);

			// Integer ranges include max, so the exclusive bound must not overflow past long.MaxValue.
			if (max < long.MaxValue)
				return r.NextInt64(min, max + 1L);

			if (min > long.MinValue)
				return r.NextInt64(min - 1L, max) + 1L;

			Span<byte> bytes = stackalloc byte[sizeof(long)];
			r.NextBytes(bytes);
			return BitConverter.ToInt64(bytes);

			static bool TryRandomBound(object value, out bool isDouble, out double d, out long l)
			{
				isDouble = false;
				d = 0.0;
				l = 0L;

				switch (value)
				{
					case null: return true;
					case long lv: l = lv; return true;
					case double dv: isDouble = true; d = dv; return true;
					case bool bv: l = bv ? 1L : 0L; return true;
				}

				if (value.TryParseLong(out l))
					return true;

				if (value.TryParseDouble(out d, true))
				{
					isDouble = true;
					return true;
				}

				_ = Errors.TypeErrorOccurred(value, typeof(double));
				return false;
			}
		}

		/// <summary>
		/// Rounds a number to a specified number of fractional digits.
		/// </summary>
		/// <param name="number">A double number to be rounded.</param>
		/// <param name="n">The number of double places in the return value.</param>
		/// <returns>For a positive <paramref name="n"/>, the rounded number as a string with exactly that many decimal places;
		/// otherwise the rounded number as an integer.
		/// </returns>
		public static object Round(object number, object n = null)
		{
			if (!number.CoerceDouble(out var num))
				return DefaultObject;

			var places = 0L;

			if (n is not null && !n.CoerceLong(out places))
				return DefaultObject;

			var mult = Math.Pow(10, places);
			num = (num >= 0.0 ? Math.Floor(num * mult + 0.5) : Math.Ceiling(num * mult - 0.5)) / mult;

			// As in AHK, which shows exactly N decimal places for display, and adds 0.2 so that the integer cast cannot
			// fall one short of a result the division left just below it.
			return places > 0 ? num.ToString("F" + places, CultureInfo.InvariantCulture) : (long)(num + (num > 0 ? 0.2 : -0.2));
		}

		/// <summary>
		/// Returns the sine of the specified angle.
		/// </summary>
		/// <param name="number">An angle, measured in radians.</param>
		/// <returns>The sine of <paramref name="n"/>.</returns>
		public static object Sin(object number) => number.CoerceDouble(out var n) ? Math.Sin(n) : DefaultObject;

		/// <summary>
		/// Returns the square root of a specified number.
		/// </summary>
		/// <param name="number">A number.</param>
		/// <returns>The positive square root of <paramref name="n"/> if positive, else an exception is thrown.</returns>
		/// <exception cref="ValueError">A <see cref="ValueError"/> exception is thrown if the value is negative.</exception>
		public static object Sqrt(object number)
		{
			if (!number.CoerceDouble(out var n))
				return DefaultObject;

			if (n < 0)
				return Errors.InvalidParameterErrorOccurred(1, "Sqrt", number);

			return Math.Sqrt(n);
		}

		/// <summary>
		/// Returns the tangent of the specified angle.
		/// </summary>
		/// <param name="number">An angle, measured in radians.</param>
		/// <returns>The tangent of <paramref name="n"/>.</returns>
		public static object Tan(object number) => number.CoerceDouble(out var n) ? Math.Tan(n) : DefaultObject;
	}
}
