using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// A model's source: a tree of nodes, once its prefabs have been put in place and what's disabled has been left out.
/// </summary>
sealed class ModelDocument
{
	readonly CompileContext context;
	readonly Dictionary<string, ModelNode> singletons = [];
	readonly Dictionary<(ModelDocNamespace, string), ModelNode> names = new( NameComparer.Instance );

	public ModelNode Root { get; }

	/// <summary>
	/// The nodes in the order files they name are loaded in, which decides the order of the model's bones: each list's own
	/// nodes, then what's in their folders, then what came from prefabs. A prefab inside a mesh is opened after that's loaded,
	/// so what it has doesn't modify it.
	/// </summary>
	public List<(ModelNode Node, ModelNode[] Modifiers)> LoadOrder { get; } = [];

	ModelDocument( CompileContext context, ModelNode root )
	{
		this.context = context;
		Root = root;
	}

	/// <summary>Reads a document. Its prefabs become dependencies.</summary>
	public static ModelDocument Load( CompileContext context, string text ) => Create( context, Parse( text, context ) );

	/// <summary>Makes a document of nodes that aren't in one.</summary>
	/// <param name="root">Its RootNode, with everything in it.</param>
	public static ModelDocument Create( CompileContext context, ModelNode root )
	{
		var document = new ModelDocument( context, root );
		document.Register( root );
		document.OpenPrefabs();
		return document;
	}

	/// <summary>The one node of a kind there's one of. It's empty if the document has none.</summary>
	public ModelNode Singleton( string kind )
	{
		if ( singletons.TryGetValue( kind, out var node ) ) return node;
		node = new( kind, "", new Kv3ObjectValue() );
		Root.Add( node );
		return singletons[kind] = node;
	}

	/// <summary>Everything of a kind that's anywhere in a list.</summary>
	public IEnumerable<ModelNode> In( string list, string kind ) => Singleton( list ).Below.Where( x => x.Is( kind ) );

	public ModelNode Find( ModelDocNamespace space, string name ) => string.IsNullOrEmpty( name ) ? null : names.GetValueOrDefault( (space, name) );

	/// <summary>Adds a node to a list. False, leaving it out, if its name is taken.</summary>
	public bool Add( string list, ModelNode node )
	{
		if ( node.Name.Length > 0 && !names.TryAdd( (node.Namespace, node.Name), node ) ) return false;
		Singleton( list ).Add( node );
		return true;
	}

	/// <summary>Adds a node to a list. It gets another number if its name's taken.</summary>
	public void AddRenamed( string list, ModelNode node )
	{
		if ( names.ContainsKey( (node.Namespace, node.Name) ) ) node.Name = Unused( node );
		Add( list, node );
	}

	/// <summary>Puts others in a node's place. Returns a name one of them has though it's taken, or null.</summary>
	public string Replace( ModelNode node, IEnumerable<ModelNode> others )
	{
		var (parent, index) = (node.Parent, node.Parent.Children.IndexOf( node ));
		node.Remove();
		names.Remove( (node.Namespace, node.Name) );
		foreach ( var other in others )
		{
			parent.Insert( index++, other );
			foreach ( var added in other.Below.Prepend( other ).Where( x => x.Name.Length > 0 ) )
			{
				if ( !names.TryAdd( (added.Namespace, added.Name), added ) && names[(added.Namespace, added.Name)] != added ) return added.Name;
			}
		}
		return null;
	}

	/// <summary>Reads a document's nodes, as they are.</summary>
	static ModelNode Parse( string text, CompileContext context )
	{
		Kv3Document document;
		try
		{
			document = ModelDocUpgrader.UpgradeToCurrent( Kv3TextSerializer.Parse( text ) );
		}
		catch ( Exception exception ) when ( exception is Kv3ParseException or ModelDocUpgradeException )
		{
			throw new CompileException( $"Can't read the model document: {exception.Message}", exception );
		}
		var root = document.Root.Get( "rootNode" ) ?? throw new CompileException( "The model document has no nodes" );
		return Node( root );

		ModelNode Node( Kv3Value data )
		{
			var node = new ModelNode( data.GetString( "_class" ), data.GetString( "name" ), new Kv3ObjectValue( data is Kv3ObjectValue all ? all.Members.Where( x => x.Name is not ("children" or "_class" or "name") ) : [] ) );
			foreach ( var child in data.GetArray( "children" ).Where( x => x is Kv3ObjectValue ) )
			{
				if ( !IsName( child.GetString( "name" ) ) ) context.Warning( $"'{child.GetString( "name" )}' is left out, with what's in it: names can only have letters, digits, _ and @" );
				else node.Add( Node( child ) );
			}
			return node;
		}
	}

	static bool IsName( string name ) => name.All( x => char.IsAsciiLetterOrDigit( x ) || x is '_' or '@' );

	/// <summary>Finds a new document's singletons and names. A name that's taken gets another number.</summary>
	void Register( ModelNode node )
	{
		if ( node.IsSingleton && !singletons.TryAdd( node.Kind, node ) )
		{
			node.Remove();
			return;
		}
		if ( node.Name.Length > 0 && !names.TryAdd( (node.Namespace, node.Name), node ) )
		{
			node.Name = Unused( node );
			names.Add( (node.Namespace, node.Name), node );
		}
		foreach ( var child in node.Children.ToArray() ) Register( child );
	}

	string Unused( ModelNode node )
	{
		var digits = node.Name.Length;
		while ( digits > 0 && char.IsAsciiDigit( node.Name[digits - 1] ) ) digits--;
		while ( digits < node.Name.Length && node.Name[digits] == '0' ) digits++;
		var start = node.Name[..digits];
		var number = int.TryParse( node.Name.AsSpan( digits ), out var last ) ? last : 0;
		while ( true )
		{
			var name = $"{start}{++number}";
			if ( !names.ContainsKey( (node.Namespace, name) ) ) return name;
		}
	}

	/// <summary>Goes over the document until there's nothing left to open, working out the order files are loaded in.</summary>
	void OpenPrefabs()
	{
		var visited = new HashSet<ModelNode>();
		bool opened;
		do
		{
			opened = false;
			RemoveDisabled( Root, false );
			Visit( Root );
		}
		while ( opened );

		void Visit( ModelNode parent )
		{
			var children = parent.Children.ToArray();
			foreach ( var child in children.Where( visited.Add ) )
			{
				if ( child.Kind != "Prefab" )
				{
					LoadOrder.Add( (child, [.. child.InFolders.Where( x => x.Is( "BaseMeshModifier" ) )]) );
					continue;
				}
				Open( child );
				opened = true;
			}
			foreach ( var child in children.Where( x => x.Parent is not null ) ) Visit( child );
		}
	}

	/// <summary>Takes out what's disabled, and then others can have its names. A list only loses what's in it.</summary>
	void RemoveDisabled( ModelNode node, bool isOff )
	{
		isOff |= node.Data.GetBool( "disabled" );
		foreach ( var child in node.Children.ToArray() )
		{
			if ( child.IsSingleton || !(isOff || child.Data.GetBool( "disabled" )) )
			{
				RemoveDisabled( child, isOff );
				continue;
			}
			child.Remove();
			foreach ( var gone in child.Below.Prepend( child ) )
			{
				if ( Find( gone.Namespace, gone.Name ) == gone ) names.Remove( (gone.Namespace, gone.Name) );
			}
		}
	}

	/// <summary>Puts what's in a prefab where it is, or in the document's own lists when it isn't in one.</summary>
	void Open( ModelNode prefab )
	{
		var isGlobal = prefab.Parent.Kind == "PrefabList";
		var index = isGlobal ? 0 : prefab.Parent.Children.IndexOf( prefab ) + 1;
		foreach ( var (list, node) in Contents( prefab, [] ) )
		{
			if ( !Register( node, prefab ) ) continue;
			if ( isGlobal ) (list == Root.Kind ? Root : Singleton( list )).Add( node );
			else prefab.Parent.Insert( index++, node );
		}
		prefab.Remove();
	}

	/// <summary>A prefab's nodes outside the lists they're in, each with the kind of its list. Those of prefabs inside it are among them.</summary>
	IEnumerable<(string List, ModelNode Node)> Contents( ModelNode prefab, HashSet<string> opened )
	{
		var file = prefab.Data.GetString( "target_file" );
		if ( file.Length == 0 )
		{
			context.Error( "A prefab has no file", prefab.ToString() );
			return [];
		}

		// One that has itself inside ends there
		if ( !opened.Add( file.Replace( '\\', '/' ).ToLowerInvariant() ) ) return [];
		var root = Parse( context.ReadInputText( file ), context );
		var found = In( root ).ToList();
		opened.Remove( file.Replace( '\\', '/' ).ToLowerInvariant() );
		return found;

		IEnumerable<(string, ModelNode)> In( ModelNode parent )
		{
			foreach ( var child in parent.Children.ToArray() )
			{
				if ( child.IsSingleton ) foreach ( var inside in In( child ) ) yield return inside;
				else if ( child.Data.GetBool( "disabled" ) ) continue;
				else if ( child.Kind == "Prefab" ) foreach ( var inside in Contents( child, opened ) ) yield return inside;
				else
				{
					OpenInside( child );
					yield return (parent.Kind, child);
				}
			}
		}

		void OpenInside( ModelNode node )
		{
			foreach ( var child in node.Children.ToArray() )
			{
				if ( child.Data.GetBool( "disabled" ) )
				{
					child.Remove();
					continue;
				}
				if ( child.Kind != "Prefab" )
				{
					OpenInside( child );
					continue;
				}
				var index = node.Children.IndexOf( child );
				child.Remove();
				foreach ( var (_, inside) in Contents( child, opened ).ToArray() ) node.Insert( index++, inside );
			}
		}
	}

	/// <summary>Adds the names of what's in a prefab. The document's own nodes, and prefabs before it, win over ones with the same.</summary>
	bool Register( ModelNode node, ModelNode prefab )
	{
		if ( node.Name.Length > 0 && !names.TryAdd( (node.Namespace, node.Name), node ) )
		{
			context.Warning( $"{node} in {prefab.Data.GetString( "target_file" )} is left out, as there's one with its name already" );
			return false;
		}
		node.Children.RemoveAll( x => !Register( x, prefab ) );
		return true;
	}

	/// <summary>Gives a node another name, unless there's one with that.</summary>
	public bool Rename( ModelNode node, string name )
	{
		if ( node.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) )
		{
			node.Name = name;
			return true;
		}
		if ( !names.TryAdd( (node.Namespace, name), node ) ) return false;
		names.Remove( (node.Namespace, node.Name) );
		node.Name = name;
		return true;
	}

	sealed class NameComparer : IEqualityComparer<(ModelDocNamespace Space, string Name)>
	{
		public static NameComparer Instance { get; } = new();

		public bool Equals( (ModelDocNamespace Space, string Name) one, (ModelDocNamespace Space, string Name) other ) =>
			one.Space == other.Space && one.Name.Equals( other.Name, StringComparison.OrdinalIgnoreCase );

		public int GetHashCode( (ModelDocNamespace Space, string Name) name ) => HashCode.Combine( name.Space, name.Name.GetHashCode( StringComparison.OrdinalIgnoreCase ) );
	}
}
