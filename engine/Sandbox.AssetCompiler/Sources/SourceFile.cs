using Sandbox.AssetCompiler.Sources.Dmx;
using Sandbox.AssetCompiler.Sources.Fbx;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>Reads model files by their extension.</summary>
public static class SourceFile
{
	/// <summary>
	/// Reads a file this compile depends on. Throws <see cref="CompileException"/> if it isn't there, can't be read, or is of
	/// a format nothing reads.
	/// </summary>
	public static SourceScene Load( CompileContext context, string path )
	{
		var data = context.ReadInput( path );
		var scene = Read( path, data, x => context.ReadInput( x, optional: true ) );
		foreach ( var warning in scene.Warnings ) context.Warning( $"{path}: {warning}" );
		foreach ( var origin in scene.ExportedFrom )
		{
			if ( context.Resolve( origin ) is { } file ) context.AddRelated( file.FullPath );
		}
		return scene;
	}

	/// <summary>Reads a file's bytes, which <paramref name="path"/> says the format of.</summary>
	/// <param name="open">Reads another file it needs, or gives null. OBJ files have materials in one.</param>
	public static SourceScene Read( string path, byte[] data, Func<string, byte[]> open = null )
	{
		var extension = Path.GetExtension( path ).ToLowerInvariant();
		try
		{
			var scene = extension switch
			{
				".fbx" => FbxReader.Read( data, path ),
				".dmx" => DmxReader.Read( data, path ),
				".obj" => ObjReader.Read( data, path, open ),
				".vox" => VoxReader.Read( data ),
				_ => throw new CompileException( $"{extension} files can't be read as models: {path}" ),
			};
			NameJoints( scene );
			SkinRigidMeshes( scene );
			return scene;
		}
		catch ( Exception exception ) when ( Damage( exception ) is { } damage )
		{
			throw new CompileException( $"Can't read {path}: {damage.Message}", exception );
		}

		// Meshes are read side by side, which wraps what goes wrong with them
		static Exception Damage( Exception exception ) => exception switch
		{
			AggregateException all => Damage( all.InnerExceptions[0] ),
			InvalidDataException or EndOfStreamException => exception,
			_ => null,
		};
	}

	/// <summary>Bones are found by name, so joints with one that's taken get another.</summary>
	static void NameJoints( SourceScene scene )
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var renamed = new List<string>();
		foreach ( var node in scene.Nodes )
		{
			if ( !node.IsJoint || names.Add( node.Name ) ) continue;

			var name = $"{node.Name}_duplicate";
			for ( var i = 1; !names.Add( name ); i++ ) name = $"{node.Name}_duplicate{i}";
			renamed.Add( $"{node.Name} (now {name})" );
			node.Name = name;
		}
		if ( renamed.Count > 0 ) scene.Warnings.Add( $"More than one bone is called {string.Join( ", ", renamed )}" );
	}

	/// <summary>A mesh that isn't skinned moves with the joint its node is under.</summary>
	static void SkinRigidMeshes( SourceScene scene )
	{
		foreach ( var mesh in scene.Meshes )
		{
			if ( mesh.Skin is not null || mesh.Node < 0 ) continue;

			// A joint can have a mesh itself, but one above it is preferred
			var joint = scene.Nodes[mesh.Node].Parent;
			while ( joint >= 0 && !scene.Nodes[joint].IsJoint ) joint = scene.Nodes[joint].Parent;
			if ( joint < 0 && scene.Nodes[mesh.Node].IsJoint ) joint = mesh.Node;
			if ( joint < 0 ) continue;

			mesh.Skin = new()
			{
				Joints = [joint],
				Starts = [.. Enumerable.Range( 0, mesh.Positions.Length + 1 )],
				Influences = [.. Enumerable.Repeat( (0, 1f), mesh.Positions.Length )],
			};
		}
	}
}
