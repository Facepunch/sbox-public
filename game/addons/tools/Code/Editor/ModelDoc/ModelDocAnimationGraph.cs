using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using System.IO;

namespace Editor.ModelDoc;

internal static class ModelDocAnimationGraph
{
	public static void Open( ModelDocPresenter presenter, Action<string> status )
	{
		var path = GetRootString( presenter, ModelDocAnimationExport.AnimationGraphMember );
		if ( path.Length == 0 )
		{
			status( "This model has no animation graph." );
			return;
		}

		if ( AssetSystem.FindByPath( path ) is not { CanOpenInEditor: true } asset )
		{
			status( $"Animation graph not found: {path}" );
			return;
		}

		asset.OpenInEditor();
	}

	public static async void CreateSkeleton( ModelDocPresenter presenter, Asset model, Panel owner, Action<string> status )
	{
		if ( presenter.Document is null )
			return;

		if ( await PickSaveFile( owner, GetDefaultSkeletonPath( model ), "Animation Skeleton", "skel" ) is not { } file )
			return;

		CreateSkeleton( presenter, file, owner, status );
	}

	public static async void CreateGraph( ModelDocPresenter presenter, Asset model, Panel owner, Action<string> status )
	{
		if ( presenter.Document is null )
			return;

		var path = Path.Combine( GetStartingDirectory( model ), $"{model?.Name ?? "untitled"}.ag" );
		if ( await PickSaveFile( owner, path, "Animation Graph", "ag" ) is not { } file || presenter.Document is null )
			return;

		// A second graph on the same character animates the same rig rather than forking it
		if ( FindOrCreateSkeleton( presenter, model, owner, status ) is not { } skeleton )
			return;

		File.WriteAllText( file, ModelDocAnimationExport.CreateGraph( model?.Path, skeleton ) );
		if ( AssetSystem.RegisterFile( file ) is not { } graph )
		{
			File.Delete( file );
			status( "Animation graphs have to be saved inside a project's Assets folder" );
			return;
		}

		SetRootString( presenter, "New Animation Graph", ModelDocAnimationExport.AnimationGraphMember, graph.Path );
		status( $"Created {graph.Path}" );
	}

	public static async void ConvertToClips( ModelDocPresenter presenter, Asset model, Panel owner, Action<string> status )
	{
		if ( presenter.Document is null )
			return;

		var nodes = GetNodes( presenter );
		var animations = ModelDocAnimationExport.GetAnimations( nodes ).ToArray();
		if ( animations.Length == 0 )
		{
			status( "This model has no animations to convert" );
			return;
		}

		// Every clip names the skeleton its tracks are indexed against, the same one the model's graphs animate
		if ( FindOrCreateSkeleton( presenter, model, owner, status ) is not { } skeleton )
			return;

		if ( PanelWindow.FromPanel( owner ) is not { } window || await window.PickFolder( Path.Combine( GetStartingDirectory( model ), "clips" ) ) is not { } directory )
			return;

		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var converted = 0;
		var failed = 0;

		foreach ( var animation in animations )
		{
			var name = animation.Name;
			if ( name.Length == 0 || !used.Add( name ) )
			{
				Log.Warning( name.Length == 0
					? "Skipping an animation with no name"
					: $"Skipping \"{name}\": another animation in this model already has that name" );
				failed++;
				continue;
			}

			var warnings = new List<string>();
			var clip = ModelDocAnimationExport.CreateClip( nodes, animation, skeleton, warnings );
			foreach ( var warning in warnings )
				Log.Warning( warning );

			if ( Write( Path.Combine( directory, $"{name}.anim" ), clip ) is null )
				failed++;
			else
				converted++;
		}

		status( failed > 0
			? $"Converted {converted} clips, {failed} failed - see the console"
			: $"Converted {converted} clips to {directory}" );
	}

	// Every graph and clip built for the model shares one skeleton, so it's made once and then found
	private static string FindOrCreateSkeleton( ModelDocPresenter presenter, Asset model, Panel owner, Action<string> status )
	{
		var existing = GetRootString( presenter, ModelDocAnimationExport.SkeletonMember );
		if ( existing.Length > 0 )
			return existing;

		// One that's already there was authored by someone, regenerating it would throw its masks away
		var file = GetDefaultSkeletonPath( model );
		if ( File.Exists( file ) && AssetSystem.RegisterFile( file ) is { } asset )
		{
			SetRootString( presenter, "Set Animation Skeleton", ModelDocAnimationExport.SkeletonMember, asset.Path );
			return asset.Path;
		}

		return CreateSkeleton( presenter, file, owner, status );
	}

	private static string CreateSkeleton( ModelDocPresenter presenter, string file, Panel owner, Action<string> status )
	{
		var result = ModelDocAnimationExport.CreateSkeleton( GetNodes( presenter ), LoadBones );
		if ( result.Error is not null )
		{
			status( result.Error );
			return null;
		}

		if ( Write( file, result.Document ) is not { } asset )
		{
			File.Delete( file );
			status( $"{file} has to be saved inside a project's Assets folder" );
			return null;
		}

		if ( result.LosesModifiers )
		{
			ModelDocDialog.Confirm( owner, "Create Animation Skeleton", "This model rotates or mirrors its bones, which a skeleton can't describe.\n\n" +
				"The skeleton was written at the model's scale but from otherwise unmodified source art, so it won't match until those changes are baked into the art.",
				"OK" );
		}

		SetRootString( presenter, "Create Animation Skeleton", ModelDocAnimationExport.SkeletonMember, asset.Path );
		status( $"Created {asset.Path}" );
		return asset.Path;
	}

	private static async Task<string> PickSaveFile( Panel owner, string defaultPath, string title, string extension )
	{
		if ( PanelWindow.FromPanel( owner ) is not { } window || await window.PickSaveFile( defaultPath, $"{title}|{extension}" ) is not { } file )
			return null;

		return Path.HasExtension( file ) ? file : $"{file}.{extension}";
	}

	private static IReadOnlyList<ModelDocAnimationExport.SourceBone> LoadBones( string source ) =>
		EditorUtility.GetSourceSkeleton( source ).Select( x => new ModelDocAnimationExport.SourceBone( x.Name, x.ParentName ) ).ToArray();

	private static Asset Write( string file, Kv3Document document )
	{
		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			File.WriteAllText( file, Kv3TextSerializer.Write( document ) );
			return AssetSystem.RegisterFile( file );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Failed to write {file}: {e.Message}" );
			return null;
		}
	}

	// Prefabs are expanded in place, so what they bring in counts as part of the model
	private static IReadOnlyList<ModelDocNode> GetNodes( ModelDocPresenter presenter )
	{
		var nodes = new List<ModelDocNode>();
		var visiting = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		void Visit( ModelDocNode node )
		{
			if ( ModelDocPrefabs.IsPrefab( node ) )
			{
				var target = ModelDocPrefabs.GetTarget( node );
				if ( visiting.Add( target ) )
				{
					foreach ( var content in presenter.GetPrefabContents( node ) )
						Visit( content );
					visiting.Remove( target );
				}
				return;
			}

			nodes.Add( node );
			foreach ( var child in node.Children )
				Visit( child );
		}

		Visit( presenter.Document.RootNode );
		return nodes;
	}

	private static string GetStartingDirectory( Asset model ) =>
		Path.GetDirectoryName( model?.AbsolutePath ) is { Length: > 0 } directory ? directory : Project.Current.GetAssetsPath();

	private static string GetDefaultSkeletonPath( Asset model ) =>
		Path.Combine( GetStartingDirectory( model ), $"{model?.Name ?? "untitled"}.skel" );

	private static string GetRootString( ModelDocPresenter presenter, string member ) =>
		presenter.Document?.RootNode.TryGetMember( member, out var value ) == true && ModelDocKv3Bridge.Unwrap( value ) is Kv3StringValue text
			? text.Value
			: "";

	private static void SetRootString( ModelDocPresenter presenter, string description, string member, string value )
	{
		presenter.Document.ExecuteEdit( description, document => document.RootNode.SetMember( member, new Kv3StringValue( value ) ) );
		presenter.NotifyExternalEdit( description );
	}
}
