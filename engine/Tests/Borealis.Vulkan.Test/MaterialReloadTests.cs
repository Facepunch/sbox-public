using Borealis;
using Borealis.Backend;
using Borealis.Content;
using Borealis.Source2.Materials;
using Sandbox;
using System.Collections.Generic;

namespace BorealisVulkanTests;

/// <summary>
/// A material whose file changed takes it in place, and the meshes drawing it are classified again: a standard material
/// reloaded from glass to opaque leaves the translucent pass.
/// </summary>
[TestClass]
// Each test makes and tears down a device and backend of its own; run side by side on the parallel workers, as the
// other backend lifetime classes (ContentLifetimeTests) aren't, the test host crashed now and then in native code
[DoNotParallelize]
public class MaterialReloadTests : GpuTest
{
	static MaterialFile Standard( bool translucent ) => new()
	{
		Name = "materials/test/reloaded_for_test.vmat",
		Shader = "shaders/standard.shader",
		Ints = translucent ? new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1 } : new Dictionary<string, int>(),
		Floats = new Dictionary<string, float>(),
		Vectors = new Dictionary<string, float[]>(),
		Textures = new Dictionary<string, string>(),
		IntAttributes = new Dictionary<string, int>(),
	};

	[TestMethod]
	public void ASurfaceReloadedFromGlassToOpaqueIsClassifiedAgain()
	{
		using var backend = new BackendDevice( Device );
		var material = backend.LoadMaterial( "materials/test/reloaded_for_test.vmat", Standard( true ) );
		if ( material is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		Assert.IsTrue( material.IsTranslucent );

		var draw = RenderMesh.Classified( new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material ) );
		var mesh = new RenderMesh( new BBox( new Vector3( -1 ), new Vector3( 1 ) ), [[draw]] );
		Assert.AreEqual( MeshBlend.Translucent, mesh.BlendForLod( 0 ) );
		Assert.IsFalse( mesh.MaterialsChanged );

		// Its file reloaded as opaque, in place: what holds it keeps the same material
		var compiled = backend.Surfaces.Layout( backend.Surfaces.ConversionFor( "shaders/standard.shader" ) );
		converted.Reload( compiled, Standard( false ), backend.MaterialTextureFile );
		Assert.IsFalse( material.IsTranslucent, "it takes the file's opaque state" );
		Assert.IsTrue( mesh.MaterialsChanged, "the mesh made from it while it was glass is out of date" );
		Assert.AreEqual( MeshBlend.Opaque, mesh.Reclassified().BlendForLod( 0 ) );

		// A render-state change that doesn't move it to another pass leaves its meshes alone
		var opaque = mesh.Reclassified();
		converted.Reload( compiled, Standard( false ), backend.MaterialTextureFile );
		Assert.IsFalse( opaque.MaterialsChanged );
	}

	/// <summary>
	/// A material editor's in-memory compile: a replaced material loads and reloads from the replacement, not the content,
	/// features set on the loaded file take over its own, and cleared, it reads the content again.
	/// </summary>
	[TestMethod]
	public void AReplacedMaterialLoadsAndReloadsTheReplacement()
	{
		const string path = "materials/test/replaced_for_test.vmat";
		using var backend = new BackendDevice( Device );
		backend.ReplaceMaterial( path, Standard( true ) );
		var material = backend.LoadMaterial( path );
		if ( material is not ConvertedMaterial ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		Assert.IsTrue( material.IsTranslucent, "it loads the replacement, not the content (which has no such file)" );

		backend.ReplaceMaterial( path, Standard( false ) );
		Assert.IsTrue( backend.ReloadMaterial( path ) );
		Assert.IsFalse( material.IsTranslucent, "a reload reads the new replacement, in place" );

		Assert.IsTrue( backend.SetFeaturesOnLoadedMaterial( path, new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1 } ) );
		Assert.IsTrue( material.IsTranslucent, "a feature set on the loaded file takes over the file's" );
		Assert.IsTrue( backend.SetFeaturesOnLoadedMaterial( path, null ) );
		Assert.IsFalse( material.IsTranslucent, "taken off, the file's own is back" );

		backend.ClearMaterialReplacement( path );
		Assert.IsFalse( backend.ReloadMaterial( path ), "cleared, it reads the content, which has no file: left as it was" );
		Assert.IsFalse( backend.SetFeaturesOnLoadedMaterial( "materials/test/not_loaded.vmat", null ) );
		Device.WaitIdle();
	}

	const string Held = "materials/test/held_reload_test.vmat";

	[TestMethod]
	public void ReloadNotificationCanRestoreUnsavedValuesAndFeatures()
	{
		const string path = "materials/test/reloaded_for_test.vmat";
		using var backend = new BackendDevice( Device );
		backend.ReplaceMaterial( path, Standard( false ) );
		if ( backend.LoadMaterial( path ) is not ConvertedMaterial material )
		{
			Assert.Inconclusive( "standard isn't drawn as a surface here" );
			return;
		}
		var notifications = 0;
		var twoSided = backend.LoadTwoSidedMaterial( path );
		backend.MaterialReloaded += reloaded =>
		{
			Assert.AreEqual( path, reloaded );
			notifications++;
			backend.SetValueOnLoadedMaterial( path, "g_flMetalness", [0.75f, 0, 0, 0] );
			backend.SetFeaturesOnLoadedMaterial( path, new Dictionary<string, int> { ["F_TRANSLUCENT"] = 0 } );
		};
		Assert.IsTrue( backend.ReloadMaterialFrom( path, Standard( true ) ) );
		Assert.AreEqual( 1, notifications );
		Assert.AreEqual( 0.75f, material.FloatValue( "g_flMetalness" ) );
		Assert.IsFalse( material.IsTranslucent );
		Assert.IsTrue( twoSided.DrawsTwoSided, "editor overrides must preserve the two-sided copy" );
		backend.SetFeaturesOnLoadedMaterial( path, null );
		Assert.IsTrue( twoSided.DrawsTwoSided, "clearing editor overrides must preserve the two-sided copy" );
		Assert.IsFalse( backend.ReloadMaterialFrom( path, null ) );
		Assert.AreEqual( 1, notifications, "a failed reload must not notify" );
		Device.WaitIdle();
	}
	const string First = "materials/test/held_reload_first.vtex";

	[TestMethod]
	public void FileAttributesReloadWithTheSurface()
	{
		using var backend = new BackendDevice( Device );
		backend.ReplaceMaterial( Held, Standard( false ) );
		var material = backend.LoadMaterial( Held );
		var edited = Standard( false );
		((Dictionary<string, int>)edited.IntAttributes)["AnimatesVertices"] = 1;
		Assert.IsTrue( backend.ReloadMaterialFrom( Held, edited ) );
		Assert.AreEqual( true, material.AnimatesVertices );
		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Standard( false ) ) );
		Assert.AreEqual( false, material.AnimatesVertices, "removing an attribute restores the shader default" );
		Device.WaitIdle();
	}

	[TestMethod]
	public void ChangingShaderReplacesTheLayoutInPlace()
	{
		using var backend = new BackendDevice( Device );
		backend.ReplaceMaterial( Held, Standard( false ) );
		if ( backend.LoadMaterial( Held ) is not ConvertedMaterial material )
		{
			Assert.Inconclusive( "standard isn't drawn as a surface here" );
			return;
		}
		var twoSided = (ConvertedMaterial)backend.LoadTwoSidedMaterial( Held );
		var initialShader = material.Shader;
		var initialSize = material.RecordSize;
		var initialHash = material.LayoutHash;
		var changed = WithTextures( "shaders/water.shader", new() );
		var layout = backend.Surfaces.Layout( backend.Surfaces.ConversionFor( changed.Shader ) );
		Assert.AreNotEqual( initialShader, layout.Path, "exercise a different surface layout" );
		Assert.IsTrue( backend.ReloadMaterialFrom( Held, changed ) );
		Assert.AreSame( material, backend.LoadMaterial( Held ), "draws keep their material reference" );
		Assert.AreEqual( layout.Path, material.Shader );
		Assert.AreEqual( layout.Material.Size, material.RecordSize );
		Assert.AreEqual( material.Shader, twoSided.Shader );
		Assert.AreEqual( material.LayoutHash, twoSided.LayoutHash );
		Assert.IsTrue( twoSided.DrawsTwoSided );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Standard( false ) ), "revert returns to the old shader" );
		Assert.AreEqual( initialShader, material.Shader );
		Assert.AreEqual( initialSize, material.RecordSize );
		Assert.AreEqual( initialHash, material.LayoutHash );
		Assert.IsTrue( backend.SetValueOnLoadedMaterial( Held, "g_flMetalness", [0.5f, 0, 0, 0] ) );
		Assert.AreEqual( 0.5f, material.FloatValue( "g_flMetalness" ) );
		Device.WaitIdle();
	}
	const string Second = "materials/test/held_reload_second.vtex";
	const string Unread = "materials/test/held_reload_unread.vtex";

	static MaterialFile WithTextures( string shader, Dictionary<string, string> textures ) => new()
	{
		Name = Held,
		Shader = shader,
		Ints = new Dictionary<string, int>(),
		Floats = new Dictionary<string, float>(),
		Vectors = new Dictionary<string, float[]>(),
		Textures = textures,
		IntAttributes = new Dictionary<string, int>(),
	};

	static MaterialFile Colored( string texture ) => WithTextures( "shaders/standard.shader", texture is null
		? new Dictionary<string, string>()
		: new Dictionary<string, string> { ["g_tColor"] = texture, ["g_tHeldReloadUnread"] = Unread } );

	/// <summary>
	/// A surface material a model holds, reloaded from texture A to B to none and then from a file that's gone: each reload
	/// holds what its fields take and lets go of what they took before, a texture field the file no longer names is empty
	/// again, a texture no field takes isn't read, and the gone file leaves it as it was. Released, it holds nothing.
	/// </summary>
	[TestMethod]
	public void AReloadedSurfaceHoldsWhatItTakesAndLetsTheRestGo()
	{
		using var backend = new BackendDevice( Device );
		backend.ReadAhead( Held, Colored( First ) );
		if ( backend.ModelMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		var first = converted.Texture( "g_tColor" );
		Assert.IsNotNull( first );
		Assert.AreEqual( 1, backend.TextureLife( First ).Holders );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "A is let go" );
		Assert.AreEqual( 1, backend.TextureLife( Second ).Holders, "B is held once" );
		Assert.AreNotSame( first, converted.Texture( "g_tColor" ) );
		if ( converted.Fallback is null ) Assert.AreEqual( 0, backend.TextureLife( Unread ).Holders, "a texture no field takes isn't read" );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( null ) ) );
		Assert.IsNull( converted.Texture( "g_tColor" ), "a texture the file no longer names is empty again" );
		Assert.AreEqual( 0, backend.TextureLife( Second ).Holders, "B is let go" );

		Assert.IsFalse( backend.ReloadMaterialFrom( Held, null ), "a file that's gone leaves it as it was" );
		var freed = backend.MaterialsFreed;
		backend.ReleaseModelMaterial( Held );
		Assert.AreEqual( freed + 1, backend.MaterialsFreed );
		Assert.AreEqual( 0, backend.TextureLife( Unread ).Holders );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material and its two-sided copy (<see cref="BackendDevice.LoadTwoSidedMaterial"/>) reload together, each holding what
	/// it takes, and let go together.
	/// </summary>
	[TestMethod]
	public void ATwoSidedCopyReloadsWithItsMaterial()
	{
		using var backend = new BackendDevice( Device );
		backend.ReadAhead( Held, Colored( First ) );
		if ( backend.ModelMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		backend.ReadAhead( Held, Colored( First ) );
		var twoSided = (ConvertedMaterial)backend.LoadTwoSidedMaterial( Held );
		Assert.AreNotSame( converted, twoSided );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		var second = converted.Texture( "g_tColor" );
		Assert.IsNotNull( second );
		Assert.AreSame( second, twoSided.Texture( "g_tColor" ), "the copy takes B too" );
		Assert.AreEqual( default, backend.TextureLife( First ), "A is let go: held by nothing, pinned by nothing, freed" );
		Assert.AreEqual( (2, false), backend.TextureLife( Second ), "B is held by each" );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		Assert.AreEqual( 2, backend.TextureLife( Second ).Holders, "reloaded again, each still holds it once" );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( null ) ) );
		Assert.IsNull( converted.Texture( "g_tColor" ) );
		Assert.IsNull( twoSided.Texture( "g_tColor" ), "the copy's is empty too" );
		Assert.AreEqual( default, backend.TextureLife( Second ), "B is freed" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material loaded for good (<see cref="BackendDevice.LoadMaterial(string)"/>) holds the textures it reads rather than
	/// pinning them, so a reload that replaces one frees it.
	/// </summary>
	[TestMethod]
	public void APinnedMaterialsReplacedTextureIsFreed()
	{
		using var backend = new BackendDevice( Device );
		backend.ReadAhead( Held, Colored( First ) );
		if ( backend.LoadMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		Assert.AreEqual( (1, false), backend.TextureLife( First ), "held by the material, not pinned" );
		var freed = backend.TexturesFreed;
		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		Assert.AreEqual( default, backend.TextureLife( First ), "A is gone" );
		Assert.IsTrue( backend.TexturesFreed > freed, "and its image freed" );
		Assert.IsNotNull( converted.Texture( "g_tColor" ) );
		Device.WaitIdle();
	}

	/// <summary>
	/// A texture compiled again under the same name (<see cref="BackendDevice.ReloadTexture"/>: an image's settings changed) is
	/// read again, and a material drawing it takes the new one from the file it has, holding it once as before; the one it
	/// replaces is let go of. One not loaded isn't read.
	/// </summary>
	[TestMethod]
	public void AReloadedTextureIsTakenByTheMaterialsDrawingIt()
	{
		using var backend = new BackendDevice( Device );
		backend.ReadAhead( Held, Colored( First ) );
		if ( backend.LoadMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		var before = converted.Texture( "g_tColor" );
		Assert.IsNotNull( before );

		Assert.IsTrue( backend.ReloadTexture( First ) );
		var after = converted.Texture( "g_tColor" );
		Assert.IsNotNull( after );
		Assert.AreNotSame( before, after, "the material takes the texture read again, though its file isn't in the content" );
		Assert.IsFalse( before.IsValid, "the one it replaces is let go of" );
		Assert.AreEqual( (1, false), backend.TextureLife( First ), "held once, as before" );

		Assert.IsFalse( backend.ReloadTexture( "materials/test/not_loaded_for_reload.vtex" ) );
		Device.WaitIdle();
	}

	/// <summary>
	/// A reload one of whose textures can't be read (thrown) changes nothing and holds nothing it read, each time it's
	/// tried; a reload without it takes the file, and released the material holds nothing.
	/// </summary>
	[TestMethod]
	public void AReloadWithAnUnreadableTextureChangesNothing()
	{
		const string corrupt = "materials/test/held_reload_corrupt.vtex";
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-held-reload-corrupt-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "materials", "test" ) );
		System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "materials", "test", "held_reload_corrupt.vtex_c" ), "version https://git-lfs.github.com/spec/v1\noid sha256:0\nsize 1\n" );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Content.Add( folder );
			backend.ReadAhead( Held, Colored( First ) );
			if ( backend.ModelMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
			var first = converted.Texture( "g_tColor" );
			var both = WithTextures( "shaders/standard.shader", new Dictionary<string, string> { ["g_tColor"] = Second, ["g_tNormal"] = corrupt } );

			Assert.ThrowsException<System.IO.InvalidDataException>( () => backend.ReloadMaterialFrom( Held, both ) );
			Assert.AreSame( first, converted.Texture( "g_tColor" ), "the surface is as it was" );
			Assert.AreEqual( (1, false), backend.TextureLife( First ), "still held as it was" );
			Assert.AreEqual( 0, backend.TextureLife( Second ).Holders, "the texture read before the bad one isn't held" );
			Assert.AreEqual( 0, backend.TextureLife( corrupt ).Holders, "nor the bad one" );

			// Tried again it's read again (nothing kept its placeholder), and changes nothing again
			Assert.ThrowsException<System.IO.InvalidDataException>( () => backend.ReloadMaterialFrom( Held, both ) );
			Assert.AreSame( first, converted.Texture( "g_tColor" ) );
			Assert.AreEqual( 0, backend.TextureLife( Second ).Holders );
			Assert.AreEqual( 0, backend.TextureLife( corrupt ).Holders );

			Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ), "without the bad one it takes the file" );
			Assert.AreNotSame( first, converted.Texture( "g_tColor" ) );
			Assert.AreEqual( 0, backend.TextureLife( First ).Holders );
			backend.ReleaseModelMaterial( Held );
			Assert.AreEqual( 0, backend.TextureLife( Second ).Holders, "released, it holds nothing" );
			Assert.AreEqual( 0, backend.TextureLife( corrupt ).Holders );
			Device.WaitIdle();
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A material's first load one of whose textures can't be read (thrown), as a model's, as one loaded for good and as a
	/// two-sided copy, holds nothing it read and leaves nothing holding the material; loaded again without it, it holds its
	/// textures once, and a model's released goes with them.
	/// </summary>
	[TestMethod]
	public void AFailedFirstLoadHoldsNothing()
	{
		const string corrupt = "materials/test/held_load_corrupt.vtex";
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-held-load-corrupt-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "materials", "test" ) );
		System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "materials", "test", "held_load_corrupt.vtex_c" ), "version https://git-lfs.github.com/spec/v1\noid sha256:0\nsize 1\n" );
		try
		{
			using var backend = new BackendDevice( Device );
			backend.Content.Add( folder );
			var bad = WithTextures( "shaders/standard.shader", new Dictionary<string, string> { ["g_tColor"] = First, ["g_tNormal"] = corrupt } );
			var good = Colored( First );
			var loads = new (string Path, Func<string, GpuMaterial> Load)[]
			{
				("materials/test/held_load_model.vmat", backend.ModelMaterial),
				("materials/test/held_load_pinned.vmat", backend.LoadMaterial),
				("materials/test/held_load_two_sided.vmat", backend.LoadTwoSidedMaterial),
			};

			foreach ( var (path, load) in loads )
			{
				backend.ReadAhead( path, bad );
				try
				{
					load( path );
					Assert.Inconclusive( "the unreadable texture didn't throw" );
				}
				catch ( System.IO.InvalidDataException )
				{
				}

				Assert.AreEqual( 0, backend.TextureLife( First ).Holders, $"{path}: the texture read before the bad one isn't held" );
				Assert.AreEqual( 0, backend.TextureLife( corrupt ).Holders, $"{path}: nor the bad one" );
				Assert.AreEqual( 0, backend.MaterialHolds( path ), $"{path}: the material holds nothing" );

				backend.ReadAhead( path, good );
				if ( load( path ) is not ConvertedMaterial ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
				Assert.AreEqual( 1, backend.TextureLife( First ).Holders, $"{path}: loaded again, its texture held once" );
				Assert.AreEqual( 1, backend.MaterialHolds( path ) );
				if ( path == loads[0].Path )
				{
					var freed = backend.MaterialsFreed;
					backend.ReleaseModelMaterial( path );
					Assert.AreEqual( freed + 1, backend.MaterialsFreed, "the model's material goes: the failed load didn't hold it" );
					Assert.AreEqual( 0, backend.TextureLife( First ).Holders );
				}
				else if ( path == loads[1].Path )
				{
					// Replaced by a reload, so the next path starts with it held by nothing
					Assert.IsTrue( backend.ReloadMaterialFrom( path, Colored( Second ) ) );
					Assert.AreEqual( 0, backend.TextureLife( First ).Holders, $"{path}: replaced, let go" );
				}
			}

			Device.WaitIdle();
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}

	/// <summary>A reload notice for a material that isn't loaded (the engine sends one for every reloaded path) reads nothing.</summary>
	[TestMethod]
	public void AReloadOfAMaterialNotLoadedReadsNothing()
	{
		var empty = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-held-reload-unread-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( empty );
		try
		{
			var asked = new List<string>();
			var content = new ContentFiles( empty ) { Resolve = name => { lock ( asked ) asked.Add( name ); return null; } };
			using var backend = new BackendDevice( Device, content );
			lock ( asked ) asked.Clear();
			Assert.IsFalse( backend.ReloadMaterial( "materials/test/not_loaded.vmat" ) );
			lock ( asked ) Assert.IsFalse( asked.Any( a => a.Contains( "not_loaded", StringComparison.OrdinalIgnoreCase ) ), string.Join( ", ", asked ) );
			Device.WaitIdle();
		}
		finally
		{
			System.IO.Directory.Delete( empty, true );
		}
	}

	/// <summary>
	/// A model's material whose shader (named under a folder the added one isn't in) still doesn't load is made from its file
	/// again on every reload of the shader (<see cref="BackendDevice.ReloadMaterialsOfShader"/>): each time it holds what it
	/// reads in place of what it held, not as well, and released it holds nothing.
	/// </summary>
	[TestMethod]
	public void RepeatedShaderReloadsKeepOneSetOfHolds()
	{
		// Content with no error material to fall back to, so it draws its own file's textures meanwhile; a vfx shader's
		// compiled bytes to add (the test project's own: the game's shaders are all Slang)
		if ( Fixtures.WithCompiledShaders().TryRead( "shaders/unlit.shader" ) is not { } compiled ) { Missing.Content( "No compiled vfx test shader" ); return; }
		var empty = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-held-reload-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( empty );
		using var backend = new BackendDevice( Device, new ContentFiles( empty ) );
		var file = WithTextures( "shaders/held_reload/held_reload_test.shader", new Dictionary<string, string> { ["g_tColor"] = First } );
		backend.ReadAhead( Held, file );
		var material = backend.ModelMaterial( Held );
		Assert.IsInstanceOfType<BackendMaterial>( material );
		var holds = backend.MaterialHolds( Held );
		Assert.AreEqual( 1, holds, "it holds what it was made with" );

		backend.Shaders.Add( "held_reload_test.shader", compiled );
		for ( int i = 0; i < 3; i++ )
		{
			Assert.AreEqual( 1, backend.ReloadMaterialsOfShader( "held_reload_test.shader" ), "made from its file again" );
			Assert.AreEqual( holds, backend.MaterialHolds( Held ), $"reload {i}: one set of holds" );
		}

		backend.ReleaseModelMaterial( Held );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "released, it holds nothing" );
		Device.WaitIdle();
		System.IO.Directory.Delete( empty, true );
	}

	/// <summary>
	/// A compiling material's stand-in (<see cref="BackendDevice.StandInSurface"/>) draws each texture the material binds for
	/// the variable the file names it for: two variables the file gives the same texture, each set to its own in code, keep
	/// their own.
	/// </summary>
	[TestMethod]
	public void AStandInBorrowsEachVariablesTexture()
	{
		using var backend = new BackendDevice( Device );
		var file = WithTextures( "shaders/held_reload/package.shader", new Dictionary<string, string> { ["g_tColor"] = First, ["g_tNormal"] = First } );
		var color = (BackendTexture)backend.HoldTexture( "materials/test/standin_color.vtex" );
		var normal = (BackendTexture)backend.HoldTexture( "materials/test/standin_normal.vtex" );
		using var material = new BackendMaterial( "standin_test", null, file, new Dictionary<string, BackendTexture>( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = color, ["g_tNormal"] = normal } );
		using var made = backend.StandInSurface( material, file );
		if ( made is not ConvertedMaterial standIn ) { Assert.Inconclusive( "no standard surface here" ); return; }
		if ( standIn.Texture( "g_tNormal" ) is null ) { Assert.Inconclusive( "the standard surface has no normal texture here" ); return; }
		Assert.AreSame( color, standIn.Texture( "g_tColor" ) );
		Assert.AreSame( normal, standIn.Texture( "g_tNormal" ), "the normal map's own, not the colour's" );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "the file's texture isn't read again" );
		Device.WaitIdle();
	}

	/// <summary>Shader modules that are still compiling every shader until <see cref="Ready"/>, then give opaque render states.</summary>
	sealed class CompilingModules : Borealis.Shaders.IShaderModules
	{
		public volatile bool Ready;
		public bool Has( Borealis.Shaders.ShaderFile shader ) => true;
		public Borealis.Shaders.ModuleProgram Compile( Borealis.Shaders.ShaderFile shader, Borealis.Shaders.ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) => Ready ? null : Borealis.Shaders.ModuleProgram.Pending;
		public IReadOnlyList<(int State, Borealis.Shaders.ShaderVariable Variable)> PixelRenderStates( Borealis.Shaders.ShaderFile shader, Borealis.Shaders.ShaderMode mode, ReadOnlySpan<int> features ) => Ready ? [] : null;
		public Borealis.Shaders.ShaderFile Describe( string compiledPath ) => null;
		public bool CoveredByStandardSurface( Borealis.Shaders.ShaderFile shader ) => true;
	}

	/// <summary>
	/// A package material asked for its stand-in while its pixel state is still compiling has none, asked again it still
	/// has none, and once the compile is done (modules that don't count their stages, so nothing but the next ask tells) it
	/// has one, kept from then on.
	/// </summary>
	[TestMethod]
	public void APendingStandInIsMadeOnceItsShaderIsReady()
	{
		using var backend = new BackendDevice( Device );
		if ( Fixtures.WithCompiledShaders().TryRead( "shaders/unlit.shader" ) is not { } compiled ) { Missing.Content( "No compiled vfx test shader" ); return; }
		if ( !backend.Surfaces.HasConversions ) { Assert.Inconclusive( "no surfaces here" ); return; }
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.ReadOutdated( EmbeddedSourceTests.Outdated( compiled, null ), "shaders/standin_pending_test.shader" );
		if ( shader.Outdated is null || shader.Modes.Count == 0 ) { Assert.Inconclusive( "the shader isn't read as outdated" ); return; }
		backend.Shaders.Load( BackendDevice.CompilingStandInShader );
		var modules = new CompilingModules();
		backend.Shaders.Modules = modules;

		var file = WithTextures( shader.Name, new Dictionary<string, string>() );
		using var material = new BackendMaterial( "standin_pending_test", shader, file, null );
		Assert.IsNull( backend.CompilingStandInFor( material ), "compiling: no stand-in yet" );
		Assert.IsNull( backend.CompilingStandInFor( material ), "still compiling" );

		modules.Ready = true;
		var standIn = backend.CompilingStandInFor( material );
		Assert.IsNotNull( standIn, "ready: the stand-in is made" );
		Assert.AreSame( standIn, backend.CompilingStandInFor( material ), "and kept" );
		Device.WaitIdle();
	}
}
