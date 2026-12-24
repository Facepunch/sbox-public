using Borealis.Source2.Materials;
using System.IO;

namespace Sandbox;

internal static partial class EngineMaterialServices
{
	/// <summary>Create a runtime material from a compiled Source 2 VMAT on the main thread.</summary>
	internal static Material FromVmat( string name, MaterialFile file, string shader, Func<string, Texture> resolveTexture )
	{
		ThreadSafe.AssertIsMainThread();
		if ( string.IsNullOrWhiteSpace( shader ) ) throw new InvalidDataException( $"No shader for '{file.Shader}' in {name}" );
		var material = Material.Create( name, shader );
		if ( material is null ) return null;

		Texture Resolve( string path ) => string.IsNullOrEmpty( path ) ? null
			: resolveTexture( path );

		foreach ( var (key, value) in file.Vectors ) material.Set( key, Vector( value ) );
		foreach ( var (key, value) in file.Floats ) material.Set( key, value );
		foreach ( var (key, value) in file.Ints )
		{
			if ( key.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) ) material.SetFeature( key, value );
			else material.Set( key, value );
		}
		foreach ( var (key, path) in file.Textures )
			if ( Resolve( path ) is { } texture ) material.Set( key, texture );

		var attributes = material.Attributes;
		foreach ( var (key, value) in file.IntAttributes ) attributes.Set( key, value );
		foreach ( var (key, value) in file.FloatAttributes ) attributes.Set( key, value );
		foreach ( var (key, value) in file.VectorAttributes ) attributes.Set( key, Vector( value ) );
		foreach ( var (key, value) in file.StringAttributes ) attributes.Set( key, value );
		foreach ( var (key, path) in file.TextureAttributes )
			if ( Resolve( path ) is { } texture ) attributes.Set( key, texture );

		return material;

		static Vector4 Vector( float[] v ) => new( v[0], v[1], v[2], v[3] );
	}
}
