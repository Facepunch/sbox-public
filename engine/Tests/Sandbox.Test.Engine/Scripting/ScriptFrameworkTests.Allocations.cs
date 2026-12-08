using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Sandbox.Engine;

namespace ScriptingTests;

public partial class ScriptFrameworkTests
{
	/// <summary>
	/// Looking up prevalidated contracts only copies member references into the caller's list.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void FixedFrameworkContractsAllocateNothingAfterWarmup()
	{
		Type[] types =
		[
			typeof( BinaryPrimitives ), typeof( System.IO.Stream ), typeof( JsonSerializer ), typeof( Convert ),
			typeof( Encoding ), Encoding.UTF8.GetType(), typeof( Span<byte> ), typeof( ReadOnlyMemory<byte> )
		];
		var members = new List<MemberInfo>();

		foreach ( var type in types )
		{
			members.Clear();
			ScriptFrameworkApi.AddMembers( type, members );
			Assert.IsTrue( members.Count > 0, type.FullName );
		}

		Allocations.AssertSettles( "Framework contract lookups", () =>
		{
			foreach ( var type in types )
			{
				members.Clear();
				ScriptFrameworkApi.AddMembers( type, members );
			}
		} );
	}

	/// <summary>
	/// A script reads an integer from an existing buffer without copying its byte slice.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void ReadingAnEndianValueFromASliceAllocatesNothingAfterWarmup()
	{
		byte[] bytes = [99, 42, 0, 0, 0];
		var script = GlobalContext.Current.Scripting.CreateScript(
			"return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1));" );
		Assert.IsTrue( script.With( "bytes", bytes ).Compile(), script.LastError?.Message );

		var result = 0;
		Allocations.AssertSettles( "Reading an integer from a byte slice", () =>
		{
			result = script.With( "bytes", bytes ).RunAndReturn<int>();
		} );
		Assert.AreEqual( 42, result );
	}
}
