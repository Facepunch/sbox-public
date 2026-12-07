using System;
using System.Runtime.InteropServices;

namespace Sandbox.Test.Interop;

/// <summary>
/// Tests string and buffer marshalling in Interop and InteropData.
/// </summary>
[TestClass]
public unsafe class InteropRuntimeTests
{
	/// <summary>
	/// Checks UTF-16 decoding against the supplied byte length.
	/// </summary>
	[TestMethod]
	public void GetWStringUsesByteLengthNotCharCount()
	{
		const string expected = "Hello";
		IntPtr ptr = Marshal.StringToHGlobalUni( expected + "TRAILING" );
		try
		{
			string decoded = Sandbox.Interop.GetWString( ptr, expected.Length * sizeof( char ) );
			Assert.AreEqual( expected, decoded );
			Assert.AreEqual( string.Empty, Sandbox.Interop.GetWString( ptr, 0 ) );
			Assert.IsNull( Sandbox.Interop.GetWString( ptr, -2 ) );
			Assert.IsNull( Sandbox.Interop.GetWString( IntPtr.Zero, 10 ) );
		}
		finally
		{
			Marshal.FreeHGlobal( ptr );
		}
	}

	/// <summary>
	/// Checks UTF-8 decoding for strings larger than the cache limit.
	/// </summary>
	[TestMethod]
	public void GetCachedStringDecodesStringsAboveCacheLimit()
	{
		string longText = new string( 'a', 128 );
		IntPtr ptr = Marshal.StringToCoTaskMemUTF8( longText );
		try
		{
			Assert.AreEqual( longText, Sandbox.Interop.GetCachedString( ptr ) );
		}
		finally
		{
			Marshal.FreeCoTaskMem( ptr );
		}
	}

	/// <summary>
	/// Checks that array conversion rejects negative native byte lengths.
	/// </summary>
	[TestMethod]
	public void InteropDataTakeArrayRejectsNegativeLength()
	{
		byte dummy = 0;
		var data = new InteropData( &dummy, -4 );
		Assert.ThrowsException<InvalidOperationException>( () => data.TakeArray<int>() );
	}
}
