using System;
using Sandbox.Generator;
using System.IO;
using System.Reflection;

namespace EngineTests;

/// <summary>
/// Game code's typed class for a Slang surface (<see cref="SurfaceClassWriter"/>), compiled against the engine and used on
/// real materials: its properties read and set the material's own values, so two objects on one material agree, one made
/// on a material that has values reads them, by the names Borealis draws them with, a texture set to null goes back to the
/// material's own, and integers read as they draw. A new material of it reads its fields' defaults.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SurfaceClassMaterialTests
{
	const string Rock = "sbox-surface\t1\ntype\tRock\nshader\tshaders/complex.shader\nfile\trock.slang\n"
		+ "field\tTint\tTint\tfloat\t3\t1,0.5,0.25\tColor\t\t\t\n"
		+ "field\tRoughnessScale\tRoughnessScale\tfloat\t1\t1\tRoughness\t0\t2\t\n"
		+ "field\tUseMask\tUseMask\tbool\t1\t1\t\t\t\t\n"
		+ "field\tColor\tColor\ttexture\t1\t\tColor\t\t\tsrgb\n"
		+ "field\tCount\tCount\tint\t1\t5\t\t\t\t\n"
		+ "field\tLayers\tLayers\tuint\t1\t3\t\t\t\t\n";

	// standard's fields as its description has them (MaterialClassWriter.Describe): a float with a default and a texture
	const string Standard = "sbox-surface\t1\ntype\tStandard\nshader\tshaders/standard.shader\nfile\tstandard.shader\n"
		+ "field\tRoughnessScaleFactor\tRoughnessScaleFactor\tfloat\t1\t1\tRoughness\t0\t2\t\n"
		+ "field\tColor\tColor\ttexture\t1\t\tColor\t\t\tsrgb\n"
		+ "field\tDetailBlendFactor\tDetailBlendFactor\tfloat\t1\t1\t\t0\t1\t\n"
		+ "field\tUseUnlit\tF_UNLIT\tbool\t1\t0\t\t\t\t\n";

	static Type rock, standard;

	static Task<Type> StandardType() => Task.FromResult( standard ??= Compile( Standard, "Standard" ) );

	/// <summary>The material the scene draws for <paramref name="material"/> on Borealis.Vulkan: standard's surface.</summary>
	static Borealis.Backend.ConvertedMaterial Drawn( Material material ) =>
		Sandbox.Rendering.Bridge.MirrorContent.Material( material ) as Borealis.Backend.ConvertedMaterial ?? throw new AssertFailedException( "the scene draws it as standard's surface" );

	sealed class DeviceHost( Borealis.GpuDevice device ) : Borealis.RenderHost
	{
		public override Borealis.GpuDevice Device => device;
	}

	/// <summary>The class as game code gets it (SurfaceClassWriter from the surface's description), compiled against the engine.</summary>
	static Task<Type> RockType() => Task.FromResult( rock ??= Compile( Rock, "Rock" ) );

	/// <summary>The class as game code gets it (SurfaceClassWriter from the surface's description), compiled against the engine.</summary>
	static Type Compile( string description, string type )
	{
		var code = SurfaceClassWriter.Write( description, "SurfaceClassMaterial" );
		Assert.IsNotNull( code );
		var references = AppDomain.CurrentDomain.GetAssemblies().Where( a => !a.IsDynamic && !string.IsNullOrEmpty( a.Location ) )
			.Select( a => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile( a.Location ) );
		var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create( "SurfaceClassMaterial" + Guid.NewGuid().ToString( "N" ),
			[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText( code )], references,
			new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions( Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary ) );
		using var stream = new MemoryStream();
		var emitted = compilation.Emit( stream );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) + "\n" + code );
		return Assembly.Load( stream.ToArray() ).GetType( $"SurfaceClassMaterial.Surfaces.{type}", true );
	}

	static object On( Type type, Material material ) => Activator.CreateInstance( type, material );

	static T Get<T>( object surface, string name ) => (T)surface.GetType().GetProperty( name ).GetValue( surface );

	static void Set( object surface, string name, object value ) => surface.GetType().GetProperty( name ).SetValue( surface, value );

	static Material Fresh() => Material.Load( "materials/dev/primary_white.vmat" ).CreateCopy();

	[TestMethod]
	public async Task TwoObjectsOnOneMaterialAgree()
	{
		var type = await RockType();
		var material = Fresh();
		var a = On( type, material );
		var b = On( type, material );

		Set( a, "Tint", new Vector3( 0.1f, 0.2f, 0.3f ) );
		Set( a, "RoughnessScale", 1.5f );
		Set( a, "UseMask", false );
		Assert.AreEqual( new Vector3( 0.1f, 0.2f, 0.3f ), Get<Vector3>( b, "Tint" ) );
		Assert.AreEqual( 1.5f, Get<float>( b, "RoughnessScale" ) );
		Assert.IsFalse( Get<bool>( b, "UseMask" ) );

		Set( b, "RoughnessScale", 0.25f );
		Assert.AreEqual( 0.25f, Get<float>( a, "RoughnessScale" ), "and the first reads what the second set" );
	}

	[TestMethod]
	public async Task AnObjectOnAMaterialReadsItsValues()
	{
		var type = await RockType();
		var material = Fresh();
		material.Set( "Tint", new Vector3( 0.7f, 0.6f, 0.5f ) );
		material.Set( "Count", 9 );
		var surface = On( type, material );
		Assert.AreEqual( new Vector3( 0.7f, 0.6f, 0.5f ), Get<Vector3>( surface, "Tint" ), "the material's value, not the field's default" );
		Assert.AreEqual( 9, Get<int>( surface, "Count" ) );

		material.Set( "Tint", new Vector3( 0, 1, 0 ) );
		Assert.AreEqual( new Vector3( 0, 1, 0 ), Get<Vector3>( surface, "Tint" ), "a value set on the material later" );
	}

	/// <summary>
	/// A texture set to null goes back to the material's own: both objects on the material, and the material the scene
	/// draws on Borealis.Vulkan, have the file's texture again, not the one code set.
	/// </summary>
	[TestMethod]
	public async Task ATextureSetToNullGoesBackToTheMaterialsOwn()
	{
		TestGraphics.Require();
		var type = await StandardType();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var material = Fresh();
			var a = On( type, material );
			var b = On( type, material );
			var own = Get<Texture>( a, "Color" );
			Assert.IsNotNull( own, "primary_white's colour (g_tColor)" );
			var ownDrawn = Drawn( material ).Texture( "g_tColor" );
			Assert.IsNotNull( ownDrawn );

			using var red = Texture.Create( 4, 4 ).WithData( Enumerable.Repeat( (byte)255, 64 ).ToArray() ).Finish();
			Set( a, "Color", red );
			Assert.AreSame( red, Get<Texture>( b, "Color" ) );
			var held = Drawn( material );
			Assert.AreNotSame( ownDrawn, held.Texture( "g_tColor" ), "the scene draws the texture code set" );

			Set( a, "Color", null );
			Assert.AreSame( own, Get<Texture>( a, "Color" ), "the file's again" );
			Assert.AreSame( own, Get<Texture>( b, "Color" ) );
			Assert.IsFalse( material.SetInCode?.ContainsKey( "Color" ) ?? false, "nothing set in code for it" );
			Assert.AreSame( ownDrawn, held.Texture( "g_tColor" ), "the material the scene's draws hold has the file's texture again" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}
	}

	/// <summary>
	/// standard's class on an untouched copy of primary_white reads the file's values by the names Borealis fills its fields
	/// from (<c>g_flRoughnessScaleFactor</c> for RoughnessScaleFactor, <c>g_tColor</c> for Color), as the scene draws them; a value
	/// set through the prefixed name is what both objects then read, and what the scene draws.
	/// </summary>
	[TestMethod]
	public async Task PropertiesReadTheFilesValuesByTheNamesTheyDrawWith()
	{
		TestGraphics.Require();
		var type = await StandardType();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var material = Fresh();
			var a = On( type, material );
			var b = On( type, material );
			Assert.AreEqual( 1f, Get<float>( a, "RoughnessScaleFactor" ), "the file's g_flRoughnessScaleFactor" );
			Assert.AreEqual( 1f, Drawn( material ).FloatValue( "g_flRoughnessScaleFactor" ) );
			Assert.IsNotNull( Get<Texture>( a, "Color" ), "the file's g_tColor" );

			material.Set( "g_flRoughnessScaleFactor", 0.4f );
			Assert.AreEqual( 0.4f, Get<float>( a, "RoughnessScaleFactor" ) );
			Assert.AreEqual( 0.4f, Get<float>( b, "RoughnessScaleFactor" ) );
			Assert.AreEqual( 0.4f, Drawn( material ).FloatValue( "g_flRoughnessScaleFactor" ) );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}
	}

	/// <summary>
	/// An integer property reads what code set exactly, an int or uint past float's exact range through both objects on the
	/// material; one set as a vector reads its x rounded as Borealis rounds it (an int as native loads a file's, in every
	/// component, reads as itself; 2.6 reads 3); setting an int leaves y zero for anything reading the vector.
	/// </summary>
	[TestMethod]
	public async Task IntegersReadAsTheyDraw()
	{
		var type = await RockType();
		var material = Fresh();
		var a = On( type, material );
		var b = On( type, material );
		foreach ( var value in new[] { 16_777_217, -16_777_217, 123_456_789, int.MaxValue, int.MinValue, 0, 7 } )
		{
			Set( a, "Count", value );
			Assert.AreEqual( value, Get<int>( a, "Count" ) );
			Assert.AreEqual( value, Get<int>( b, "Count" ) );
		}

		foreach ( var value in new[] { 4_000_000_001u, uint.MaxValue, 16_777_217u, 3u } )
		{
			Set( a, "Layers", value );
			Assert.AreEqual( value, Get<uint>( b, "Layers" ) );
		}

		material.Set( "Count", new Vector4( 3, 3, 3, 3 ) );
		Assert.AreEqual( 3, Get<int>( a, "Count" ) );
		material.Set( "Count", new Vector4( 2, 5, 0, 0 ) );
		Assert.AreEqual( 2, Get<int>( a, "Count" ) );
		material.Set( "Count", 2.6f );
		Assert.AreEqual( (int)MathF.Round( 2.6f ), Get<int>( a, "Count" ) );
		material.Set( "Count", 16_777_217 );
		Assert.AreEqual( 16_777_217, Get<int>( b, "Count" ) );
		Assert.AreEqual( new Vector4( 16_777_216f, 0, 0, 0 ), material.GetVector4( "Count" ), "the int as a float, nothing else in the vector" );
	}

	/// <summary>
	/// Writes through either name of one field (the property's bare name, the file's prefixed one), in either order, leave one
	/// value: what both objects read and the scene draws is the last written. A texture set by its prefixed name is cleared
	/// through the property, and the material the scene's draws already hold has the file's texture again. An int set on the
	/// material reaches the drawn record.
	/// </summary>
	[TestMethod]
	public async Task EitherNameOfAFieldIsOneValue()
	{
		TestGraphics.Require();
		var type = await StandardType();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var material = Fresh();
			var a = On( type, material );
			var b = On( type, material );
			Set( a, "RoughnessScaleFactor", 0.2f );
			var held = Drawn( material );
			material.Set( "g_flRoughnessScaleFactor", 0.4f );
			Assert.AreEqual( 0.4f, Get<float>( a, "RoughnessScaleFactor" ) );
			Assert.AreEqual( 0.4f, Get<float>( b, "RoughnessScaleFactor" ) );
			Assert.AreEqual( 0.4f, held.FloatValue( "g_flRoughnessScaleFactor" ) );

			material.Set( "g_flRoughnessScaleFactor", 0.3f );
			Set( b, "RoughnessScaleFactor", 0.6f );
			Assert.AreEqual( 0.6f, Get<float>( a, "RoughnessScaleFactor" ) );
			Assert.AreEqual( 0.6f, held.FloatValue( "g_flRoughnessScaleFactor" ) );
			Assert.AreEqual( 1, material.SetInCode.Count, "one value for the field" );

			material.Set( "g_flRoughnessScaleFactor", 2 );
			Assert.AreEqual( 2f, held.FloatValue( "g_flRoughnessScaleFactor" ), "an int set on the material reaches the record" );

			var own = Get<Texture>( a, "Color" );
			var ownDrawn = held.Texture( "g_tColor" );
			using var red = Texture.Create( 4, 4 ).WithData( Enumerable.Repeat( (byte)255, 64 ).ToArray() ).Finish();
			material.Set( "g_tColor", red );
			Assert.AreSame( red, Get<Texture>( b, "Color" ) );
			Assert.AreNotSame( ownDrawn, held.Texture( "g_tColor" ) );
			Set( a, "Color", null );
			Assert.AreSame( own, Get<Texture>( b, "Color" ), "cleared through the other name" );
			Assert.AreSame( ownDrawn, held.Texture( "g_tColor" ), "the draws holding the material draw its own texture again" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}
	}

	/// <summary>
	/// A field the material's file doesn't set reads its default, as the scene draws it; set to zero, it reads zero. A field a
	/// feature fills reads the feature: set through the property, then <c>SetFeature</c>, it reads the later one, as drawn.
	/// </summary>
	[TestMethod]
	public async Task DefaultsAndFeaturesReadAsTheyDraw()
	{
		TestGraphics.Require();
		var type = await StandardType();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var material = Fresh();
			var surface = On( type, material );
			Assert.AreEqual( Drawn( material ).FloatValue( "DetailBlendFactor" ), Get<float>( surface, "DetailBlendFactor" ), "as drawn" );
			Assert.AreEqual( 1f, Get<float>( surface, "DetailBlendFactor" ), "its default" );
			material.Set( "DetailBlendFactor", 0f );
			Assert.AreEqual( 0f, Get<float>( surface, "DetailBlendFactor" ), "an explicit zero" );
			Assert.AreEqual( 0f, Drawn( material ).FloatValue( "DetailBlendFactor" ) );

			Set( surface, "UseUnlit", true );
			Assert.IsTrue( Get<bool>( surface, "UseUnlit" ) );
			Assert.AreEqual( 1, Drawn( material ).FeatureValue( "F_UNLIT" ) );
			material.SetFeature( "F_UNLIT", 0 );
			Assert.IsFalse( Get<bool>( surface, "UseUnlit" ), "the later feature" );
			Assert.AreEqual( 0, Drawn( material ).FeatureValue( "F_UNLIT" ) );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}
	}

	[TestMethod]
	public async Task ANewMaterialReadsTheDefaults()
	{
		var type = await RockType();
		var surface = Activator.CreateInstance( type );
		Assert.IsNotNull( Get<Material>( surface, "Material" ) );
		Assert.AreEqual( new Vector3( 1, 0.5f, 0.25f ), Get<Vector3>( surface, "Tint" ) );
		Assert.AreEqual( 1f, Get<float>( surface, "RoughnessScale" ) );
		Assert.IsTrue( Get<bool>( surface, "UseMask" ) );
		Assert.AreEqual( 5, Get<int>( surface, "Count" ) );
		Assert.AreEqual( 3u, Get<uint>( surface, "Layers" ) );
	}
}
