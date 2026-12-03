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
	/// Qt string arguments use UTF-16 while returned Qt strings use the common string result.
	/// </summary>
	[TestMethod]
	public void QStringArgumentsAndReturnsUseTheirOwnWireTypes()
	{
		var definition = new Definition();
		var native = Class.Parse( true, false, "class", "QtObject" );
		var method = Function.Parse( "QString Translate( QString text );" );
		var field = Variable.Parse( "QString title;" );
		native.Functions.Add( method );
		native.Variables.Add( field );
		definition.Classes.Add( native );

		TypeResolver.Resolve( definition );

		Assert.AreEqual( "const QChar *", method.Parameters[0].DelegateType( Side.Native, Dir.Incoming ) );
		Assert.AreEqual( "InteropString", method.Return.DelegateType( Side.Native, Dir.Outgoing ) );
		Assert.AreEqual( "InteropString", field.Return.DelegateType( Side.Native, Dir.Outgoing ) );
	}

	/// <summary>
	/// Native span inputs carry the byte length of the pinned slice.
	/// </summary>
	[TestMethod]
	[DataRow( "byte", "byte" )]
	[DataRow( "QPointF", "Vector2" )]
	public void SpanInputsCarryTheirByteLength( string element, string managedElement )
	{
		var definition = new Definition();
		var native = Class.Parse( true, true, "class", "NativeBuffers" );
		var method = Function.Parse( $"void Consume( {element}[] state );" );
		native.Functions.Add( method );
		definition.Classes.Add( native );

		TypeResolver.Resolve( definition );

		var array = method.Parameters[0];
		Assert.AreEqual( $"ReadOnlySpan<{managedElement}>", array.ManagedType );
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
}
