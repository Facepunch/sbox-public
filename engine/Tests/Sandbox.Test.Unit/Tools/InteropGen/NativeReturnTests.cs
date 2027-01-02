using Facepunch.InteropGen;

namespace Sandbox.Test.Tools.InteropGen;

/// <summary>
/// Checks the wire signatures where native returns and inputs share the same .def spelling.
/// </summary>
[TestClass]
public class NativeReturnTests
{
	/// <summary>
	/// A string field has a snapshot getter and a pointer setter. A native callback caller owns its result.
	/// </summary>
	[TestMethod]
	public void StringOwnershipFollowsTheCallDirection()
	{
		var definition = new Definition();
		var native = Class.Parse( true, false, "class", "NativeObject" );
		var field = Variable.Parse( "string name;" );
		native.Variables.Add( field );
		definition.Classes.Add( native );

		var managed = Class.Parse( false, true, "class", "Callbacks" );
		var callback = Function.Parse( "string GetName();" );
		managed.Functions.Add( callback );
		definition.Classes.Add( managed );

		TypeResolver.Resolve( definition );

		Assert.AreEqual( "InteropString", field.Return.DelegateType( Side.Native, Dir.Outgoing ) );
		Assert.AreEqual( "global::Sandbox.InteropData", field.Return.DelegateType( Side.Managed, Dir.Incoming ) );
		Assert.AreEqual( "return self->name;", field.Return.ReturnWrapCall( "self->name", Side.Native ) );
		Assert.AreEqual( "const char*", field.Return.DelegateType( Side.Native, Dir.Incoming ) );
		Assert.AreEqual( "_str_value.Pointer", field.Return.ToInterop( Side.Managed, "value" ) );
		Assert.AreEqual( "global::Sandbox.InteropData", callback.Return.DelegateType( Side.Managed, Dir.Incoming ) );
		Assert.AreEqual( "InteropString", callback.Return.DelegateType( Side.Native, Dir.Outgoing ) );
		Assert.AreEqual( "CUtlString", callback.Return.NativeType );
		StringAssert.Contains( callback.Return.ToInterop( Side.Managed, "GetName()" ), "FromCallbackString( GetName() )" );
		StringAssert.Contains( callback.Return.ReturnWrapCall( "GetName()", Side.Native ), "TakeCallbackResult()" );
	}

	/// <summary>
	/// Native span inputs carry the byte length of the pinned slice.
	/// </summary>
	[TestMethod]
	public void SpanInputsCarryTheirByteLength()
	{
		var definition = new Definition();
		var native = Class.Parse( true, true, "class", "NativeBuffers" );
		var method = Function.Parse( "void Consume( byte[] state );" );
		native.Functions.Add( method );
		definition.Classes.Add( native );

		TypeResolver.Resolve( definition );

		var array = method.Parameters[0];
		Assert.AreEqual( "ReadOnlySpan<byte>", array.ManagedType );
		Assert.AreEqual( "InteropBytes", array.DelegateType( Side.Native, Dir.Incoming ) );
		Assert.AreEqual( "global::Sandbox.InteropData", array.DelegateType( Side.Managed, Dir.Outgoing ) );
		StringAssert.Contains( array.WrapFunctionCall( "Consume();", Side.Managed ), "MemoryMarshal.AsBytes( state )" );
		StringAssert.Contains( array.ToInterop( Side.Managed ), "_bytes_state.Length" );
	}

	/// <summary>
	/// A native array result is copied into its final managed element type. Native byte-array inputs carry their length.
	/// </summary>
	[TestMethod]
	[DataRow( "byte", "ReadOnlySpan<byte>" )]
	[DataRow( "ulong", "ulong*" )]
	public void ArraySnapshotsUseTheDeclaredElementType( string element, string inputType )
	{
		var definition = new Definition();
		var native = Class.Parse( true, true, "class", "NativeArrays" );
		var method = Function.Parse( $"{element}[] Copy( {element}[] source, int count );" );
		native.Functions.Add( method );
		definition.Classes.Add( native );

		TypeResolver.Resolve( definition );

		Assert.AreEqual( $"{element}[]", method.Return.ManagedType );
		Assert.AreEqual( "InteropBytes", method.Return.DelegateType( Side.Native, Dir.Outgoing ) );
		Assert.AreEqual( "global::Sandbox.InteropData", method.Return.DelegateType( Side.Managed, Dir.Incoming ) );
		Assert.AreEqual( inputType, method.Parameters[0].ManagedType );
	}

	/// <summary>
	/// Every owned output is taken, and so released, even when taking another one throws.
	/// </summary>
	[TestMethod]
	public void EachOwnedOutputIsTakenWhenAnotherFails()
	{
		var definition = new Definition();
		var native = Class.Parse( true, true, "class", "NativeOutputs" );
		var method = Function.Parse( "void Get( out float[] positions, out uint[] indices );" );
		native.Functions.Add( method );
		definition.Classes.Add( native );

		TypeResolver.Resolve( definition );

		var call = "Get();";
		foreach ( var parameter in method.Parameters )
			call = parameter.WrapFunctionCall( call, Side.Managed );

		var inner = "global::Sandbox.InteropData _out_positions = default; try { Get(); } finally { positions = _out_positions.TakeArray<float>(); }";
		Assert.AreEqual( $"global::Sandbox.InteropData _out_indices = default; try {{ {inner} }} finally {{ indices = _out_indices.TakeArray<uint>(); }}", call );
	}
}
