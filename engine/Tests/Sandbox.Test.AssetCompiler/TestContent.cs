using System.Text;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;

namespace TestAssetCompiler;

/// <summary>Content folders for one test, deleted after it.</summary>
sealed class TestContent : IDisposable
{
	readonly string root = Directory.CreateTempSubdirectory( "assetcompiler" ).FullName;

	public ContentMounts Mounts { get; }

	public TestContent()
	{
		foreach ( var mod in new[] { "core", "game" } ) Directory.CreateDirectory( Path.Combine( root, mod ) );
		Mounts = new ContentMounts( [new( "core", Path.Combine( root, "core" ) ), new( "game", Path.Combine( root, "game" ) )] );
	}

	public string Write( string path, byte[] data, string mod = "game" )
	{
		var full = Path.Combine( root, mod, path );
		Directory.CreateDirectory( Path.GetDirectoryName( full ) );
		File.WriteAllBytes( full, data );
		return full;
	}

	public string Write( string path, string text, string mod = "game" ) => Write( path, Encoding.UTF8.GetBytes( text ), mod );

	public CompileSession Compile( string path, byte[] input = null, params TypeCompiler[] compilers )
	{
		var options = new CompileOptions { Mounts = Mounts };
		var session = new CompileSession( compilers.Length > 0 ? options with { Compilers = new CompilerSet( compilers ) } : options );
		session.Compile( path, input );
		return session;
	}

	/// <summary>Compiles, expecting that to work, and reads the result back.</summary>
	public ResourceFile Build( string path, params TypeCompiler[] compilers )
	{
		var session = Compile( path, null, compilers );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		return ResourceFile.Read( session.Outputs[^1].Data );
	}

	public string FullPath( string path, string mod = "game" ) => Path.Combine( root, mod, path );

	public void Dispose() => Directory.Delete( root, true );
}
