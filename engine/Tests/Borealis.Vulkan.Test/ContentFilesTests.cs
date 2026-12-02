using Borealis.Source2;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Finding compiled files: the folders first, then the host's resolver (a game package's files, named by hash on disk).
/// </summary>
[TestClass]
public class ContentFilesTests
{
	[TestMethod]
	public void FindAsksTheResolverAfterTheFolders()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-content-{Guid.NewGuid():N}" );
		var loose = Path.Combine( folder, "loose" );
		var cache = Path.Combine( folder, "cache" );
		Directory.CreateDirectory( Path.Combine( loose, "shaders" ) );
		Directory.CreateDirectory( cache );
		try
		{
			File.WriteAllText( Path.Combine( loose, "shaders", "both.shader_c" ), "loose" );
			var hashed = Path.Combine( cache, "hud_glow.0123abcd.shader_c" );
			File.WriteAllText( hashed, "package" );
			var both = Path.Combine( cache, "both.4567cdef.shader_c" );
			File.WriteAllText( both, "package" );

			var asked = new List<string>();
			var files = new ContentFiles( loose )
			{
				Resolve = path =>
				{
					asked.Add( path );
					return path switch
					{
						"shaders/hud_glow.shader_c" => hashed,
						"shaders/both.shader_c" => both,
						"shaders/gone.shader_c" => Path.Combine( cache, "gone.shader_c" ),
						_ => null,
					};
				},
			};

			Assert.AreEqual( hashed, files.Find( "shaders/hud_glow.shader" ), "a package's file is where the resolver says" );
			Assert.AreEqual( "package", System.Text.Encoding.UTF8.GetString( files.TryRead( "/shaders/hud_glow.shader" ) ) );
			Assert.AreEqual( Path.GetFullPath( Path.Combine( loose, "shaders", "both.shader_c" ) ), Path.GetFullPath( files.Find( "shaders/both.shader" ) ), "loose files win" );
			Assert.IsNull( files.Find( "shaders/gone.shader" ), "a resolved path that isn't on disk isn't found" );
			Assert.IsNull( files.Find( "shaders/none.shader" ) );
			CollectionAssert.DoesNotContain( asked, "shaders/both.shader_c", "the resolver isn't asked for what a folder has" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Fallback folders (the rest of the engine's GAME search path: the menu's compiled files) come after the folders, and
	/// for a resource before a package's file the resolver finds, as the engine resolves one; a shader looks in the package
	/// first, so a game's shadows the engine's. What only they have is found there.
	/// </summary>
	[TestMethod]
	public void FallbacksAreSearchedAfterTheFolders()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-content-{Guid.NewGuid():N}" );
		var loose = Path.Combine( folder, "loose" );
		var menu = Path.Combine( folder, "menu" );
		var cache = Path.Combine( folder, "cache" );
		Directory.CreateDirectory( Path.Combine( loose, "models" ) );
		Directory.CreateDirectory( Path.Combine( menu, "models" ) );
		Directory.CreateDirectory( cache );
		try
		{
			File.WriteAllText( Path.Combine( loose, "models", "both.vmdl_c" ), "loose" );
			File.WriteAllText( Path.Combine( menu, "models", "both.vmdl_c" ), "menu" );
			File.WriteAllText( Path.Combine( menu, "models", "packaged.vmdl_c" ), "menu" );
			File.WriteAllText( Path.Combine( menu, "models", "grass.vmdl_c" ), "menu" );
			var packaged = Path.Combine( cache, "packaged.0123abcd.vmdl_c" );
			File.WriteAllText( packaged, "package" );

			var files = new ContentFiles( loose ) { Resolve = path => path == "models/packaged.vmdl_c" ? packaged : null };
			files.AddFallback( menu );
			files.AddFallback( Path.Combine( folder, "missing" ) );

			Assert.AreEqual( 1, files.Fallbacks.Count, "a folder that isn't there isn't searched" );
			Assert.AreEqual( "loose", System.Text.Encoding.UTF8.GetString( files.TryRead( "models/both.vmdl" ) ), "the folders win" );
			Assert.AreEqual( Path.GetFullPath( Path.Combine( menu, "models", "packaged.vmdl_c" ) ), Path.GetFullPath( files.Find( "models/packaged.vmdl" ) ), "a fallback's resource comes before a package's" );
			Assert.AreEqual( packaged, files.Find( "models/packaged.vmdl", out var fromRoot ), "a package's comes first where a shader is looked for" );
			Assert.IsFalse( fromRoot );
			Assert.AreEqual( Path.GetFullPath( Path.Combine( menu, "models", "grass.vmdl_c" ) ), Path.GetFullPath( files.Find( "models/grass.vmdl" ) ), "what only a fallback has is found there" );
			Assert.IsNull( files.Find( "models/none.vmdl" ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>The game's content searches the menu's assets last, as the engine's GAME search path does.</summary>
	[TestMethod]
	public void TheGameSearchesTheMenusAssetsLast()
	{
		var files = ContentFiles.FindGame();
		if ( files.Roots.Count == 0 ) Missing.Content( "No game folder" );
		var menu = Path.Combine( Path.GetDirectoryName( files.Roots[0] ), "addons", "menu", "Assets" );
		if ( !Directory.Exists( menu ) ) Missing.Content( "No menu assets" );

		Assert.AreEqual( Path.GetFullPath( menu ), files.Fallbacks[^1] );
		CollectionAssert.DoesNotContain( files.Roots.ToList(), Path.GetFullPath( menu ), "the folders stay core and citizen" );
	}

	/// <summary>
	/// A name that climbs out of the search folders (<c>..</c> or a rooted path) finds nothing in the folders, the fallbacks,
	/// the packages or the host's resolvers, while nested names below a folder still resolve.
	/// </summary>
	[TestMethod]
	public void NamesOutsideTheFoldersAreNotFound()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-content-{Guid.NewGuid():N}" );
		var root = Path.Combine( folder, "root" );
		var fallback = Path.Combine( folder, "fallback" );
		Directory.CreateDirectory( Path.Combine( root, "materials", "deep" ) );
		Directory.CreateDirectory( Path.Combine( fallback, "models" ) );
		try
		{
			File.WriteAllText( Path.Combine( root, "materials", "deep", "ok.vmat_c" ), "root" );
			File.WriteAllText( Path.Combine( fallback, "models", "ok.vmdl_c" ), "fallback" );
			File.WriteAllText( Path.Combine( root, "ok.shader" ), "source" );
			var secret = Path.Combine( folder, "secret.vmat_c" );
			File.WriteAllText( secret, "secret" );
			File.WriteAllText( Path.Combine( folder, "secret.shader" ), "secret" );

			var asked = new List<string>();
			var files = new ContentFiles( root )
			{
				Resolve = path => { asked.Add( path ); return null; },
				ResolveSource = path => { asked.Add( path ); return null; },
			};
			files.AddFallback( fallback );

			Assert.IsNotNull( files.Find( "materials/deep/ok.vmat" ), "a nested name in a folder resolves" );
			Assert.IsNotNull( files.Find( "materials/deep/../deep/ok.vmat" ), "a name that stays in the folder resolves" );
			Assert.IsNotNull( files.Find( "models/ok.vmdl" ), "a fallback's nested name resolves" );
			Assert.IsNotNull( files.FindSource( "ok.shader" ) );

			Assert.IsNull( files.Find( "../secret.vmat" ), "a parent segment doesn't leave the folders" );
			Assert.IsNull( files.Find( "materials/../../secret.vmat" ) );
			Assert.IsNull( files.Find( "materials\\..\\..\\secret.vmat" ), "nor with back slashes" );
			Assert.IsNull( files.Find( "../secret.vmat", out _ ), "nor for a shader lookup, which tries the fallbacks after the resolver" );
			Assert.IsNull( files.Find( "../root/../secret.vmat" ) );
			Assert.IsNull( files.Find( secret ), "a rooted name isn't searched" );
			Assert.IsNull( files.TryRead( "../secret.vmat" ) );
			Assert.IsTrue( files.TryReadPrefixPooled( "../secret.vmat", long.MaxValue ).IsNull );
			Assert.IsNull( files.FindSource( "../secret.shader" ), "a source name stays in the folders too" );
			Assert.IsNull( files.FindSource( Path.Combine( folder, "secret.shader" ) ) );
			Assert.IsFalse( asked.Any( x => x.Contains( ".." ) || Path.IsPathRooted( x ) ), $"the resolvers aren't asked for names outside the folders: {string.Join( ", ", asked )}" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
