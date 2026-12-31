using System;
using Sandbox.AssetCompiler.ModelTools;

namespace Editor.ModelEditor;

public static partial class ModelDoc
{
	public static bool Open => ModelAsset is not null;

	public static Asset ModelAsset { get; set; }

	public static List<string> GetMorphChannels( string filename )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( filename );
		ThreadSafe.AssertIsMainThread();
		var scene = EditorUtility.ReadSourceFile( filename );
		foreach ( var warning in scene.Warnings )
			Log.Warning( $"{filename}: {warning}" );

		return ModelSource.MorphChannels( scene );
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
		if ( System.IO.Path.GetExtension( filename ).ToLowerInvariant() is not (".fbx" or ".dmx") )
			throw new InvalidOperationException( $"Only FBX and DMX files have animation, not {filename}" );

		var takes = ModelSource.Takes( EditorUtility.ReadSourceFile( filename ), filename );
		frameCount = (uint)take < takes.Count ? takes[take].FrameCount : 0;
		return takes.ConvertAll( x => x.Name );
	}
}
