using System.Linq;

namespace CompilingTests.CodeAccess;

// BitArray.CopyTo writes through a pinned pointer bounded by the length, which another thread could grow through Length
[TestClass]
[DoNotParallelize]
public class BitArrayEscapeTest
{
	[DataTestMethod]
	[DataRow( "public static class P { public static void M( System.Collections.BitArray a ) => a.Length = 64; }" )]
	[DataRow( "public static class P { public static void M( System.Collections.BitArray a ) => a.Length++; }" )]
	public void SettingLength_Is_Rejected( string source )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: true );

		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.Collections.BitArray.set_Length" ) ), $"Expected a BitArray.Length access error: {result}" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static object M() => new System.Collections.BitArray( 8 ); }" )]
	[DataRow( "public static class P { public static void M( System.Collections.BitArray a, bool[] d ) => a.CopyTo( d, 0 ); }" )]
	[DataRow( "public static class P { public static bool M( System.Collections.BitArray a, System.Collections.BitArray b ) { a.Set( 1, true ); return a.And( b ).Get( 1 ) && a.Length > 0; } }" )]
	public void UsingBitArray_Is_Allowed( string source )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: true );

		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}
}
