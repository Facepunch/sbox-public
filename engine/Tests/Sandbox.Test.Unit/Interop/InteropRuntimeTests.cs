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
