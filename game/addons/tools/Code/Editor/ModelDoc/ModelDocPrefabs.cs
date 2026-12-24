using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Schema;
using System.IO;

namespace Editor.ModelDoc;

internal sealed class ModelDocPrefabs
{
	private readonly Dictionary<string, ModelDocDocument> _documents =
		new( OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal );

	public static bool IsPrefab( ModelDocNode node ) =>
		node is not null && string.Equals( node.ClassName, "Prefab", StringComparison.Ordinal );

	public static string GetTarget( ModelDocNode node ) =>
		IsPrefab( node ) && node.TryGetMember( "target_file", out var value ) && value is Kv3StringValue text
			? text.Value
			: "";

	private ModelDocDocument Load( string target )
	{
		var path = ResolveTargetPath( target );
		if ( path is null )
			return null;

		if ( _documents.TryGetValue( path, out var cached ) )
			return cached;

		if ( !File.Exists( path ) )
			return null;

		try
		{
			var document = ModelDocDocument.Load( path );
			_documents[path] = document;
			return document;
		}
		catch ( Exception exception )
		{
			Log.Warning( $"ModelDoc: could not load prefab '{target}': {exception.Message}" );
			return null;
		}
	}

	public ModelDocDocument FindDocument( ModelDocNode node )
	{
		while ( node?.Parent is { } parent ) node = parent;
		return _documents.Values.FirstOrDefault( x => x.RootNode.Value == node?.Value );
	}

	public static string ResolveTargetPath( string target )
	{
		if ( string.IsNullOrWhiteSpace( target ) || FileSystem.Content?.GetFullPath( target ) is not { Length: > 0 } path )
			return null;

		return Path.GetFullPath( path );
	}

	public ModelDocDocument FindDocument( string sourcePath ) =>
		string.IsNullOrWhiteSpace( sourcePath ) ? null : _documents.GetValueOrDefault( Path.GetFullPath( sourcePath ) );

	public bool Remove( ModelDocDocument document ) =>
		FindDocument( document.SourcePath ) == document && _documents.Remove( document.SourcePath );

	public void Clear() => _documents.Clear();

	// Like native: everything below the target's singleton lists, minus names the model or an earlier prefab took
	public IReadOnlyList<ModelDocNode> GetContents( ModelDocNode prefab )
	{
		var target = Load( GetTarget( prefab ) );
		if ( target is null )
			return [];

		var root = prefab;
		while ( root.Parent is { } parent ) root = parent;

		var taken = new HashSet<(int, string)>();
		foreach ( var node in root.SelfAndDescendants() )
		{
			if ( GetNameKey( node ) is { } key )
				taken.Add( key );
		}

		foreach ( var earlier in root.SelfAndDescendants().Where( IsPrefab ).TakeWhile( x => !x.Equals( prefab ) ) )
		{
			foreach ( var node in GetClones( Load( GetTarget( earlier ) ) ) )
			{
				if ( GetNameKey( node ) is { } key )
					taken.Add( key );
			}
		}

		return GetClones( target ).Where( x => GetNameKey( x ) is not { } key || taken.Add( key ) ).ToList();
	}

	private static IEnumerable<ModelDocNode> GetClones( ModelDocDocument target ) =>
		target is null ? [] : target.RootNode.Children.SelectMany( Flatten );

	private static IEnumerable<ModelDocNode> Flatten( ModelDocNode node ) =>
		IsSingleton( node ) ? node.Children.SelectMany( Flatten ) : [node];

	private static bool IsSingleton( ModelDocNode node ) =>
		node.Schema?.CreationBehavior == ModelDocNodeCreationBehavior.OmnipresentSingleton ||
		ModelDocSchema.LegacyAnimationLists.Contains( node.ClassName );

	// Native keeps one node per name and namespace, ignoring case. Legacy classes have no schema, so they share one.
	private static (int, string)? GetNameKey( ModelDocNode node ) =>
		node.Name.Length == 0 ? null : (node.Schema is { } schema ? (int)schema.Namespace : -1, node.Name.ToLowerInvariant());

	public void Collapse( ModelDocPresenter presenter, ModelDocNode prefab, Action<string> status )
	{
		if ( !IsPrefab( prefab ) )
		{
			status( "Select a prefab node to collapse it." );
			return;
		}

		if ( prefab.Parent is not { } parent )
		{
			status( "This prefab has no parent to collapse into." );
			return;
		}

		var target = GetTarget( prefab );
		var contents = GetContents( prefab );
		if ( contents.Count == 0 )
		{
			status( $"Prefab '{target}' has no contents to collapse." );
			return;
		}

		if ( contents.Any( x => x.IsLegacyAnimation ) )
		{
			status( $"Prefab '{target}' has legacy animation data, which can't be edited anymore, so it stays a prefab." );
			return;
		}

		presenter.Document.ExecuteEdit( "Collapse Prefab", document =>
		{
			foreach ( var source in contents )
			{
				// Under the prefab list, contents go back to the list they came from
				var destination = parent;
				if ( parent.ClassName == "PrefabList" )
				{
					destination = source.Parent is { } list && IsSingleton( list ) && list.Parent is not null
						? document.RootNode.Children.FirstOrDefault( x => x.ClassName == list.ClassName ) ?? document.CreateNode( list.ClassName, document.RootNode )
						: document.RootNode;
				}

				var copy = document.CreateNode( source.ClassName, destination );
				copy.Value.Members.Clear();
				foreach ( var member in source.Members )
					copy.Value.Members.Add( new Kv3Member( member.Name, member.Value.Clone() ) );
			}

			prefab.Remove();
		} );

		presenter.Select( parent.Path );
		presenter.NotifyExternalEdit( $"Collapsed prefab '{target}' into {parent.ClassName}." );
	}

	// The compiler reads linked files from disk. Inline edited prefabs into a disposable
	// copy so the preview sees unsaved edits without touching either document.
	internal string PreviewSource( ModelDocDocument document )
	{
		var source = document.Serialize();
		if ( !_documents.Values.Any( x => x.HasUnsavedEdits ) )
			return source;

		var copy = ModelDocDocument.Parse( source, document.SourcePath );
		var presenter = new ModelDocPresenter( copy );
		foreach ( var prefab in copy.RootNode.SelfAndDescendants().Where( IsPrefab ).ToArray() )
		{
			if ( FindDocument( ResolveTargetPath( GetTarget( prefab ) ) )?.HasUnsavedEdits == true )
				Collapse( presenter, prefab, message => throw new InvalidDataException( message ) );
		}
		return copy.Serialize();
	}

	public void CollapseAll( ModelDocPresenter presenter, Action<string> status )
	{
		var prefabs = presenter.Document.RootNode.SelfAndDescendants().Where( IsPrefab ).ToArray();
		if ( prefabs.Length == 0 )
		{
			status( "This document has no prefabs." );
			return;
		}

		foreach ( var prefab in prefabs )
			Collapse( presenter, prefab, status );

		presenter.NotifyExternalEdit( $"Collapsed {prefabs.Length} prefabs." );
	}

	public static void OpenTarget( ModelDocNode prefab, Action<string> status )
	{
		var target = GetTarget( prefab );
		var path = ResolveTargetPath( target );
		if ( string.IsNullOrWhiteSpace( path ) || !File.Exists( path ) )
		{
			status( $"Could not find prefab '{target}'." );
			return;
		}

		ModelDocWindow.OpenFile( path );
	}
}
