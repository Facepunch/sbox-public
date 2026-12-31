using Borealis.Source2.Resources;
using Sandbox.AssetCompiler.Animation;

namespace Sandbox.AssetCompiler.Models;

/// <summary>The model another one is based on, which plays the animations of both, so they're made for its bones.</summary>
static class BaseModel
{
	/// <summary>Reads what a compiled model's animations are for: its bones, and what its morph controls are called.</summary>
	/// <param name="morphs">Morph controls the model has as well, which come after those.</param>
	public static (AnimationSkeleton Bones, List<string> Morphs) Read( CompileContext context, string path, IEnumerable<string> morphs )
	{
		var file = context.ReadCompiled( path ) ?? throw new CompileException( $"Can't find the base model {path}. It has to compile first" );
		try
		{
			return (Bones( Read( file.Block( "DATA" ) ).Get( "m_modelSkeleton" ) as Dictionary<string, object> ?? [] ), [.. Controls( file ).Concat( morphs ).Distinct( StringComparer.OrdinalIgnoreCase )]);
		}
		catch ( Exception exception ) when ( exception is InvalidDataException or ArgumentException )
		{
			throw new CompileException( $"Can't read the base model {path}: {exception.Message}", exception );
		}
	}

	static AnimationSkeleton Bones( Dictionary<string, object> skeleton )
	{
		var names = Items( skeleton, "m_boneName" ).Select( x => x as string ?? "" ).ToArray();
		var parents = Items( skeleton, "m_nParent" ).Select( x => (int)Number( x ) ).ToArray();
		var positions = Items( skeleton, "m_bonePosParent" ).Select( x => Numbers( x, 3 ) );
		var rotations = Items( skeleton, "m_boneRotParent" ).Select( x => Numbers( x, 4 ) );
		return new( names, parents, [.. positions.Zip( rotations, ( at, turn ) => new BoneTransform( new( at[0], at[1], at[2] ), new( turn[0], turn[1], turn[2], turn[3] ) ) )] );
	}

	/// <summary>Those of all its meshes, each once.</summary>
	static IEnumerable<string> Controls( ResourceFile file )
	{
		foreach ( var (_, offset, size) in file.Entries.Where( x => x.Type == "MRPH" ) )
		{
			foreach ( var control in Items( Read( file.Data.AsSpan( offset, size ) ), "m_FlexControllers" ).OfType<Dictionary<string, object>>() )
			{
				if ( control.Get( "m_szName" ) is string { Length: > 0 } name ) yield return name;
			}
		}
	}

	static Dictionary<string, object> Read( ReadOnlySpan<byte> block ) => block.IsEmpty ? [] : Kv3.Read( block ) as Dictionary<string, object> ?? [];

	static object[] Items( Dictionary<string, object> data, string name ) => data.Get( name ) as object[] ?? [];

	static float[] Numbers( object value, int count ) =>
		value is object[] items && items.Length == count ? [.. items.Select( Number )] : throw new InvalidDataException( "One of its bones isn't anywhere" );

	static float Number( object value ) => value is IConvertible and not string ? Convert.ToSingle( value, System.Globalization.CultureInfo.InvariantCulture ) : throw new InvalidDataException( "It has something else where a number should be" );
}
