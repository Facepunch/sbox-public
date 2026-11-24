using System.Linq;

namespace CompilingTests.CodeAccess;

// An allowed interface can inherit one that isn't. INumberBase brings ISpanFormattable, whose
// TryFormat is handed the unwritten rest of a pooled or uninitialised char buffer.
[TestClass]
[DoNotParallelize]
public class InheritedInterfaceEscapeTest
{
	static CodeAccessGate.Result Verify( string source )
	{
		var result = CodeAccessGate.Verify( source );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	const string Number = """
		using System;
		using System.Globalization;
		using System.Numerics;

		public struct N : INumberBase<N>
		{
			public static N One => default;
			public static int Radix => 2;
			public static N Zero => default;
			public static N AdditiveIdentity => default;
			public static N MultiplicativeIdentity => default;
			public static N Abs( N value ) => value;
			public static bool IsCanonical( N value ) => true;
			public static bool IsComplexNumber( N value ) => false;
			public static bool IsEvenInteger( N value ) => false;
			public static bool IsFinite( N value ) => true;
			public static bool IsImaginaryNumber( N value ) => false;
			public static bool IsInfinity( N value ) => false;
			public static bool IsInteger( N value ) => true;
			public static bool IsNaN( N value ) => false;
			public static bool IsNegative( N value ) => false;
			public static bool IsNegativeInfinity( N value ) => false;
			public static bool IsNormal( N value ) => true;
			public static bool IsOddInteger( N value ) => false;
			public static bool IsPositive( N value ) => true;
			public static bool IsPositiveInfinity( N value ) => false;
			public static bool IsRealNumber( N value ) => true;
			public static bool IsSubnormal( N value ) => false;
			public static bool IsZero( N value ) => true;
			public static N MaxMagnitude( N x, N y ) => x;
			public static N MaxMagnitudeNumber( N x, N y ) => x;
			public static N MinMagnitude( N x, N y ) => x;
			public static N MinMagnitudeNumber( N x, N y ) => x;
			public static N Parse( ReadOnlySpan<char> s, NumberStyles style, IFormatProvider provider ) => default;
			public static N Parse( string s, NumberStyles style, IFormatProvider provider ) => default;
			public static N Parse( ReadOnlySpan<char> s, IFormatProvider provider ) => default;
			public static N Parse( string s, IFormatProvider provider ) => default;
			public static bool TryParse( ReadOnlySpan<char> s, NumberStyles style, IFormatProvider provider, out N result ) { result = default; return false; }
			public static bool TryParse( string s, NumberStyles style, IFormatProvider provider, out N result ) { result = default; return false; }
			public static bool TryParse( ReadOnlySpan<char> s, IFormatProvider provider, out N result ) { result = default; return false; }
			public static bool TryParse( string s, IFormatProvider provider, out N result ) { result = default; return false; }
			static bool INumberBase<N>.TryConvertFromChecked<TOther>( TOther value, out N result ) { result = default; return false; }
			static bool INumberBase<N>.TryConvertFromSaturating<TOther>( TOther value, out N result ) { result = default; return false; }
			static bool INumberBase<N>.TryConvertFromTruncating<TOther>( TOther value, out N result ) { result = default; return false; }
			static bool INumberBase<N>.TryConvertToChecked<TOther>( N value, out TOther result ) { result = default; return false; }
			static bool INumberBase<N>.TryConvertToSaturating<TOther>( N value, out TOther result ) { result = default; return false; }
			static bool INumberBase<N>.TryConvertToTruncating<TOther>( N value, out TOther result ) { result = default; return false; }
			public bool Equals( N other ) => true;
			public string ToString( string format, IFormatProvider formatProvider ) => "";
			public bool TryFormat( Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider provider ) { charsWritten = 0; return true; }
			public static N operator +( N value ) => value;
			public static N operator +( N left, N right ) => left;
			public static N operator -( N value ) => value;
			public static N operator -( N left, N right ) => left;
			public static N operator ++( N value ) => value;
			public static N operator --( N value ) => value;
			public static N operator *( N left, N right ) => left;
			public static N operator /( N left, N right ) => left;
			public static bool operator ==( N left, N right ) => true;
			public static bool operator !=( N left, N right ) => false;
			public override bool Equals( object obj ) => obj is N;
			public override int GetHashCode() => 0;
		}
		""";

	[TestMethod]
	public void InterfaceInheritedFromAnAllowedOne_Is_Rejected()
	{
		var result = Verify( Number );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.ISpanFormattable" ) ), $"Expected an ISpanFormattable access error: {result}" );
	}

	[DataTestMethod]
	[DataRow( "using System.Numerics; public struct V : IAdditionOperators<V, V, V>, IEqualityOperators<V, V, bool>, System.IEquatable<V> { public static V operator +( V l, V r ) => l; public static bool operator ==( V l, V r ) => true; public static bool operator !=( V l, V r ) => false; public bool Equals( V o ) => true; public override bool Equals( object o ) => o is V; public override int GetHashCode() => 0; }" )]
	[DataRow( "public struct V : System.IFormattable, System.IComparable<V> { public string ToString( string format, System.IFormatProvider provider ) => \"\"; public int CompareTo( V other ) => 0; }" )]
	[DataRow( "using System.Collections; using System.Collections.Generic; public class L : IList<int>, IReadOnlyList<int> { readonly List<int> _l = new(); public int this[int i] { get => _l[i]; set => _l[i] = value; } public int Count => _l.Count; public bool IsReadOnly => false; public void Add( int x ) => _l.Add( x ); public void Clear() => _l.Clear(); public bool Contains( int x ) => _l.Contains( x ); public void CopyTo( int[] a, int i ) => _l.CopyTo( a, i ); public IEnumerator<int> GetEnumerator() => _l.GetEnumerator(); public int IndexOf( int x ) => _l.IndexOf( x ); public void Insert( int i, int x ) => _l.Insert( i, x ); public bool Remove( int x ) => _l.Remove( x ); public void RemoveAt( int i ) => _l.RemoveAt( i ); IEnumerator IEnumerable.GetEnumerator() => _l.GetEnumerator(); }" )]
	[DataRow( "public interface IMine : System.IDisposable { } public class C : IMine { public void Dispose() { } }" )]
	[DataRow( "public class C : Sandbox.Component, System.IDisposable { public void Dispose() { } }" )]
	[DataRow( "public record R( int X ) : System.IComparable<R> { public int CompareTo( R other ) => 0; }" )]
	public void AllowedInterfaces_Are_Allowed( string source )
	{
		var result = Verify( source );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}
}
