using System;
using System.IO;

namespace EngineTests;

[TestClass]
public class ShaderExpressionBoundsTest
{
	const byte Stop = 0, Nop = 1, Jump = 2, BuiltinFunction = 6, LoadLiteral = 7, Store = 8, LoadFromTemp = 9, NotEqual = 0x0e, LoadFeature = 0x1a;

	static string scratchPath;

	[ClassInitialize]
	public static void CreateScratch( TestContext context )
	{
		scratchPath = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", $"shader_expr_{Guid.NewGuid():N}" );
		Directory.CreateDirectory( scratchPath );
	}

	[ClassCleanup]
	public static void DeleteScratch()
	{
		Directory.Delete( scratchPath, true );
	}

	// Whether skin.shader shows TextureAgeColor once the ActiveIf of g_tAgeColor is this program
	static bool IsActiveWith( params byte[] program )
	{
		var bytes = File.ReadAllBytes( Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core/shaders/skin.shader_c" ) );
		var name = "g_tAgeColor\0"u8;
		var patched = 0;

		// ActiveIf( S_AGE_TEXTURE != 0 ) is stored ahead of the name as 9 bytes: load feature, load 0, not equal, stop
		for ( var at = 13; at + name.Length <= bytes.Length; at++ )
		{
			if ( !bytes.AsSpan( at, name.Length ).SequenceEqual( name ) ) continue;
			if ( BitConverter.ToInt32( bytes, at - 13 ) != 9 || bytes[at - 9] != LoadFeature || bytes[at - 7] != LoadLiteral || bytes[at - 2] != NotEqual ) continue;

			Array.Clear( bytes, at - 9, 9 );
			program.CopyTo( bytes, at - 9 );
			patched++;
		}

		Assert.IsTrue( patched > 0, "skin.shader_c no longer stores the ActiveIf this test patches." );
		Assert.IsTrue( program.Length <= 9 );

		var path = Path.Combine( scratchPath, $"{Guid.NewGuid():N}.shader" );
		File.WriteAllBytes( path + "_c", bytes );

		var shader = new Shader();
		try
		{
			Assert.IsTrue( shader.LoadCompiledForRecompile( path ) );
			return shader.native.IsUiVariableActive( "TextureAgeColor", "F_AGE_TEXTURE", 0 );
		}
		finally { shader.Destroy(); }
	}

	[TestMethod]
	public void TemporariesInRangeAreEvaluated()
	{
		Assert.IsFalse( IsActiveWith( LoadLiteral, 0, 0, 0, 0, Store, 15, LoadFromTemp, 15 ) );
		Assert.IsTrue( IsActiveWith( LoadLiteral, 0, 0, 0x80, 0x3f, Store, 15, LoadFromTemp, 15 ) );
	}

	// An expression that can't be evaluated leaves its variable active

	[TestMethod]
	public void TemporaryPastTheLastSlotFailsTheExpression()
	{
		Assert.IsTrue( IsActiveWith( LoadLiteral, 0, 0, 0, 0, Store, 16, LoadFromTemp, 16 ) );
	}

	[TestMethod]
	public void TemporaryReadBeforeItIsStoredFailsTheExpression()
	{
		Assert.IsTrue( IsActiveWith( LoadFromTemp, 3, LoadLiteral, 0, 0, 0, 0, NotEqual, Stop ) );
	}

	[TestMethod]
	public void UnknownFunctionFailsTheExpression()
	{
		Assert.IsTrue( IsActiveWith( LoadLiteral, 0, 0, 0, 0, BuiltinFunction, 0xFF, 0xFF, Stop ) );
	}

	[TestMethod]
	public void FunctionWithoutItsArgumentsFailsTheExpression()
	{
		// clamp takes three values, only one is on the stack
		Assert.IsTrue( IsActiveWith( LoadLiteral, 0, 0, 0, 0, BuiltinFunction, 7, 0, Stop ) );
	}

	[TestMethod]
	public void LoopFailsTheExpression()
	{
		Assert.IsTrue( IsActiveWith( LoadLiteral, 0, 0, 0, 0, Jump, 0, 0, Stop ) );
	}

	[TestMethod]
	public void OperandPastTheEndFailsTheExpression()
	{
		Assert.IsTrue( IsActiveWith( LoadLiteral, 0, 0, 0, 0, Nop, Nop, Nop, LoadLiteral ) );
	}
}
