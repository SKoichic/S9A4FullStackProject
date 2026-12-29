using System;
using System.Linq;

namespace FreshRoot;

internal static class MySqlStorageValidation
{
	public const int MaxSecondsDelay = 31536000;

	public static string ScopeKey(string value, string parameterName)
	{
		return AsciiToken(value, parameterName, 128);
	}

	public static string AsciiToken(string value, string parameterName, int maxLength)
	{
		if (string.IsNullOrEmpty(value) || value.Length > maxLength
			|| value.Any(c => c < '!' || c > '~'))
			throw new ArgumentException(parameterName + " must contain 1-" + maxLength + " printable ASCII characters.", parameterName);
		return value;
	}

	public static string Utf8Key(string value, string parameterName, int maxLength)
	{
		if (string.IsNullOrEmpty(value) || value.Length > maxLength || value.IndexOf('\0') >= 0)
			throw new ArgumentException(parameterName + " must contain 1-" + maxLength + " characters without NUL.", parameterName);
		return value;
	}

	public static string OptionalUtf8Key(string value, string parameterName, int maxLength)
	{
		return value == null ? null : Utf8Key(value, parameterName, maxLength);
	}

	public static string RequestHash(string value)
	{
		if (string.IsNullOrEmpty(value) || value.Length != 64 || value.Any(c => !char.IsAsciiHexDigit(c)))
			throw new ArgumentException("requestHash must be a 64-character hexadecimal SHA-256 fingerprint.", nameof(value));
		return value.ToLowerInvariant();
	}

	public static void DelaySeconds(int seconds, string parameterName)
	{
		if (seconds < 0 || seconds > MaxSecondsDelay)
			throw new ArgumentOutOfRangeException(parameterName, parameterName + " must be 0-" + MaxSecondsDelay + " seconds.");
	}

	public static long Microseconds(TimeSpan value, string parameterName)
	{
		if (value <= TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(parameterName, parameterName + " must be positive.");
		double microseconds = Math.Ceiling(value.TotalMilliseconds * 1000.0);
		if (microseconds > long.MaxValue || microseconds < 1)
			throw new ArgumentOutOfRangeException(parameterName, parameterName + " is out of range.");
		return (long)microseconds;
	}

	public static long SecondsAsMicroseconds(int seconds, string parameterName)
	{
		DelaySeconds(seconds, parameterName);
		return seconds * 1000000L;
	}

	public static string Truncate(string value, int maxLength)
	{
		if (string.IsNullOrEmpty(value))
			return "";
		if (value.Length <= maxLength)
			return value;
		int length = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
		return value.Substring(0, length);
	}
}
