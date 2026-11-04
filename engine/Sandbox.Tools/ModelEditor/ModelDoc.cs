using System;

namespace Editor.ModelEditor;

public static partial class ModelDoc
{
	public static bool Open => ModelAsset is not null;

	public static Asset ModelAsset { get; set; }

	public static List<string> GetMorphChannels( string filename )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( filename );
		ThreadSafe.AssertIsMainThread();
		if ( !EditorUtility.EnsureModelDocService() )
			throw new InvalidOperationException( "Cannot read morph channels: ModelDoc could not be initialized." );

		var list = NativeEngine.CUtlVectorString.Create( 4, 4 );
		try
		{
			NativeEngine.ModelDoc.GetMorphChannels( filename, list, out var success );
			var channels = EditorUtility.ReadStrings( list );
			if ( success == 0 )
				throw new InvalidOperationException( $"Cannot read morph channels from '{filename}'. See the console for details." );

			return channels;
		}
		finally
		{
			list.DeleteThis();
		}
	}

	public static List<string> GetMorphChannels( string filename, Sandbox.Animation.Skeleton skeleton )
	{
		ArgumentNullException.ThrowIfNull( skeleton );
		var names = GetMorphChannels( filename );
		var bones = Enumerable.Range( 0, skeleton.native.GetNumBones() )
			.Select( skeleton.native.GetBoneName ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		names.RemoveAll( name =>
		{
			if ( !bones.Contains( name ) )
				return false;

			Log.Warning( $"Skipping morph channel '{name}' from '{filename}' because it has the same name as a skeleton bone." );
			return true;
		} );
		return names;
	}

	public static List<string> GetAnimationTakes( string filename )
		=> GetAnimationTakes( filename, 0, out _ );

	public static List<string> GetAnimationTakes( string filename, int take, out int frameCount )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( filename );
		ThreadSafe.AssertIsMainThread();
		if ( !EditorUtility.EnsureModelDocService() )
			throw new InvalidOperationException( "Cannot read animation takes: ModelDoc could not be initialized." );

		var list = NativeEngine.CUtlVectorString.Create( 4, 4 );
		try
		{
			NativeEngine.ModelDoc.GetAnimationTakes( filename, take, list, out frameCount );
			return EditorUtility.ReadStrings( list );
		}
		finally
		{
			list.DeleteThis();
		}
	}
}
