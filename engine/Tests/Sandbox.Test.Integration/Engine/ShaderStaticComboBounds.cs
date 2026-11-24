using NativeEngine;
using System;
using System.IO;
using System.Text;

namespace EngineTests;

[TestClass]
public class ShaderStaticComboBoundsTest
{
	const int VertexProgram = (int)ShaderProgramType.VFX_PROGRAM_VS;
	const int Uncompressed = 1;
	const byte IntAttribute = 5;
	const string Marker = "combo_bounds_loaded";

	// A vertex shader static combo with one dynamic combo and one shader for it.
	// Its only attribute reaches the material when the combo is accepted.
	static byte[] Combo( long dynamicCombo = 0, int shader = 0, int variable = -1, uint constantBufferSize = 0, ushort bindings = 1, ushort inputSignatures = 1 )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );

		// Variables of the static combo. Both markers sit behind the entry, so nothing walks it.
		var variables = variable < 0 ? 0 : 1;
		w.Write( variables );
		w.Write( variables );
		w.Write( variables );
		if ( variable >= 0 )
		{
			w.Write( (ushort)variable );
			w.Write( (ushort)0 );
		}

		w.Write( (short)1 );
		w.Write( Encoding.ASCII.GetBytes( Marker + "\0" ) );
		w.Write( StringToken.FindOrCreate( Marker ) );
		w.Write( IntAttribute );
		w.Write( (short)-1 );
		w.Write( 0 );
		w.Write( 1 );

		w.Write( inputSignatures );
		for ( var i = 0; i < inputSignatures; i++ ) w.Write( (short)0 );

		w.Write( (ushort)1 );
		w.Write( 0 );
		w.Write( 0 );
		w.Write( 0 );

		w.Write( bindings );
		for ( var i = 0; i < bindings; i++ ) w.Write( (ushort)0xFFFF );

		w.Write( constantBufferSize );
		w.Write( (byte)0 );

		w.Write( 1 );
		w.Write( (byte)0 );
		w.Write( 4 );
		w.Write( 0 );
		w.Write( new byte[16] );

		w.Write( 1 );
		w.Write( dynamicCombo );
		w.Write( shader );
		w.Write( 5 );

		var block = new MemoryStream();
		using var b = new BinaryWriter( block );
		b.Write( -Uncompressed );
		b.Write( (int)data.Length );
		b.Write( (int)data.Length );
		b.Write( data.ToArray() );
		return block.ToArray();
	}

	// The compiled skin shader with every vertex shader static combo replaced
	static byte[] SkinShaderWith( byte[] combo )
	{
		var file = File.ReadAllBytes( Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core/shaders/skin.shader_c" ) );

		var blocks = 8 + BitConverter.ToInt32( file, 8 );
		var data = -1;
		for ( var i = 0; i < BitConverter.ToInt32( file, 12 ); i++ )
		{
			var entry = blocks + i * 12;
			if ( file.AsSpan( entry, 4 ).SequenceEqual( "SPRV"u8 ) ) data = entry + 4 + BitConverter.ToInt32( file, entry + 4 );
		}

		Assert.IsTrue( data > 0 );
		var program = data + BitConverter.ToInt32( file, data + VertexProgram * 8 );
		var size = BitConverter.ToInt32( file, data + VertexProgram * 8 + 4 );

		// The combo table is one id per combo, then one offset per combo and the program's size.
		// The first offset points right behind the table.
		for ( var table = program + 16; table < program + size - 8; table++ )
		{
			var first = BitConverter.ToInt32( file, table );
			var span = program + first - table;
			if ( first <= 0 || first > size || span < 8 || span % 4 != 0 ) continue;

			var count = span / 4 - 1;
			var offsets = new int[count + 1];
			for ( var i = 0; i <= count; i++ ) offsets[i] = BitConverter.ToInt32( file, table + i * 4 );

			var ordered = offsets[count] == size && table - count * 8 > program;
			for ( var i = 0; ordered && i < count; i++ ) ordered = offsets[i] > 0 && offsets[i + 1] <= size && offsets[i + 1] - offsets[i] >= 12 && BitConverter.ToInt32( file, program + offsets[i] ) < 0;
			for ( var i = 1; ordered && i < count; i++ ) ordered = BitConverter.ToInt64( file, table - (count - i) * 8 ) > BitConverter.ToInt64( file, table - (count - i + 1) * 8 );
			if ( !ordered ) continue;

			for ( var i = 0; i < count; i++ )
			{
				Assert.IsTrue( combo.Length <= offsets[i + 1] - offsets[i], "The crafted combo doesn't fit where a real one was." );
				combo.CopyTo( file, program + offsets[i] );
			}

			return file;
		}

		Assert.Fail( "skin.shader_c no longer has the combo table this test patches." );
		return null;
	}

	// Whether a material on this shader got the vertex shader combo's attribute
	static unsafe bool Loads( byte[] file )
	{
		var name = $"combo_bounds/{Guid.NewGuid():N}.shader";

		CVfx native;
		fixed ( byte* data = file ) native = CVfx.CreateAnonymous( name, (IntPtr)data, file.Length );

		var shader = Shader.FromNative( native, name );
		Assert.IsNotNull( shader );
		shader.IsAnonymous = true;

		var material = Material.Create( name[..^7], shader );
		try
		{
			Assert.IsNotNull( material );
			return material.Flags.GetInt( Marker ) == 1;
		}
		finally
		{
			material?.Destroy();
			shader.Destroy();
		}
	}

	[TestMethod]
	public void WellFormedComboLoads()
	{
		Assert.IsTrue( Loads( SkinShaderWith( Combo() ) ) );
	}

	[TestMethod]
	public void DynamicComboPastTheHandleArraysIsRejected()
	{
		Assert.IsFalse( Loads( SkinShaderWith( Combo( dynamicCombo: 1 ) ) ) );
		Assert.IsFalse( Loads( SkinShaderWith( Combo( dynamicCombo: -1 ) ) ) );
	}

	[TestMethod]
	public void ShaderIndexPastTheShaderArrayIsRejected()
	{
		Assert.IsFalse( Loads( SkinShaderWith( Combo( shader: 1 ) ) ) );
		Assert.IsFalse( Loads( SkinShaderWith( Combo( shader: -2 ) ) ) );
	}

	[TestMethod]
	public void VariablePastTheProgramsVariablesIsRejected()
	{
		Assert.IsFalse( Loads( SkinShaderWith( Combo( variable: 0xFFF ) ) ) );
	}

	[TestMethod]
	public void OversizedConstantBufferIsRejected()
	{
		Assert.IsFalse( Loads( SkinShaderWith( Combo( constantBufferSize: 0xFFFFFC ) ) ) );
	}

	[TestMethod]
	public void PerDynamicComboArraysOfDifferentLengthsAreRejected()
	{
		Assert.IsFalse( Loads( SkinShaderWith( Combo( bindings: 0 ) ) ) );
		Assert.IsFalse( Loads( SkinShaderWith( Combo( inputSignatures: 2 ) ) ) );
	}
}
