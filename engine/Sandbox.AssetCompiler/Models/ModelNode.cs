using System.Collections.Frozen;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// A node of a model's document. What it has set is changed as the document's modifiers are applied, so nothing is read
/// from it before they are unless it's meant to be from before.
/// </summary>
sealed class ModelNode( string kind, string name, Kv3Value data )
{
	/// <summary>The kinds each kind is, itself first.</summary>
	static readonly FrozenDictionary<string, FrozenSet<string>> bases = ModelDocSchemaData.Instance.Nodes.ToFrozenDictionary( x => x.SerializedName,
		x => ModelDocSchemaData.Instance.GetBaseChain( x.ClassName ).Select( y => y.SerializedName ).ToFrozenSet() );

	/// <summary>What it is, as the document has it ("RenderMeshFile").</summary>
	public string Kind => kind;

	public string Name { get; set; } = name;

	/// <summary>What it has set. Things it can have but doesn't are left out, not at their defaults.</summary>
	public Kv3Value Data { get; } = data;

	public ModelNode Parent { get; private set; }

	public List<ModelNode> Children { get; } = [];

	/// <summary>There's one in every document, which others are put in: a list of a kind of node.</summary>
	public bool IsSingleton { get; } = ModelDocSchema.LegacyAnimationLists.Contains( kind ) ||
		(ModelDocSchemaData.Instance.TryGetBySerializedName( kind, out var schema ) && schema.CreationBehavior == ModelDocNodeCreationBehavior.OmnipresentSingleton);

	/// <summary>Whose names it can't share.</summary>
	public ModelDocNamespace Namespace { get; } = NamespaceOf( kind );

	static ModelDocNamespace NamespaceOf( string kind )
	{
		if ( ModelDocSchemaData.Instance.TryGetBySerializedName( kind, out var schema ) ) return schema.Namespace;
		return kind switch
		{
			"AnimProxy" => ModelDocNamespace.AnimProxy,
			"IKChain" or "IKChainJoint" or "IKChainOld" or "IKJointConstraint_Hinge" or "IKJointConstraint_Plane" => ModelDocNamespace.IkChain,
			"Feet" or "Foot" => ModelDocNamespace.Feet,
			_ => ModelAnimations.IsSequence( kind ) ? ModelDocNamespace.Anim : ModelDocNamespace.Default,
		};
	}

	/// <summary>The kind of the list it goes in, or null if it doesn't go in one.</summary>
	public string List => ModelDocSchemaData.Instance.TryGetBySerializedName( kind, out var schema )
		? ModelDocSchemaData.Instance.GetBaseChain( schema.ClassName ).SelectMany( x => x.ValidParents ).FirstOrDefault( x => new ModelNode( x, "", null ).IsSingleton )
		: null;

	/// <summary>Whether it's of a kind, or of one that builds on it.</summary>
	public bool Is( string other ) => kind == other || (bases.TryGetValue( kind, out var all ) && all.Contains( other ));

	/// <summary>Everything under it, each followed by what's under that.</summary>
	public IEnumerable<ModelNode> Below => Children.SelectMany( x => x.Below.Prepend( x ) );

	/// <summary>What's directly in it, or in folders in it.</summary>
	public IEnumerable<ModelNode> InFolders => Children.SelectMany( x => x.Kind == "Folder" ? x.InFolders : [x] );

	/// <summary>The nearest node above it of a kind, or null.</summary>
	public ModelNode Above( string other )
	{
		var node = Parent;
		while ( node is not null && !node.Is( other ) ) node = node.Parent;
		return node;
	}

	public void Add( ModelNode child ) => Insert( Children.Count, child );

	public void Insert( int index, ModelNode child )
	{
		child.Parent?.Children.Remove( child );
		child.Parent = this;
		Children.Insert( index, child );
	}

	/// <summary>Takes it out of the document, with all that's under it.</summary>
	public void Remove()
	{
		Parent?.Children.Remove( this );
		Parent = null;
	}

	public void Set( string key, Kv3Value value )
	{
		var members = ((Kv3ObjectValue)Data).Members;
		var index = members.FindLastIndex( x => x.Name == key );
		if ( index < 0 ) members.Add( new( key, value ) );
		else members[index] = new( key, value );
	}

	public void Set( string key, string value ) => Set( key, (Kv3Value)value );

	public void Set( string key, float value ) => Set( key, (Kv3Value)value );

	public void Set( string key, Vector3 value ) => Set( key, Kv3Format.Vector( value ) );

	public void Set( string key, Angles value ) => Set( key, Kv3Format.Vector( new Vector3( value.pitch, value.yaw, value.roll ) ) );

	/// <summary>Sets something that's off unless it says it isn't.</summary>
	public void SetFlag( string key, bool value )
	{
		if ( value || Data.Has( key ) ) Set( key, (Kv3Value)value );
	}

	/// <summary>A copy that isn't in a document yet.</summary>
	public ModelNode Copy()
	{
		var copy = new ModelNode( Kind, Name, Data.Clone() );
		foreach ( var child in Children ) copy.Add( child.Copy() );
		return copy;
	}

	/// <summary>It with everything under it, as documents have it.</summary>
	public Kv3Value ToKv3()
	{
		var all = new Kv3ObjectValue() { { "_class", Kind } };
		if ( Name.Length > 0 ) all.Add( "name", Name );
		if ( Data is Kv3ObjectValue data ) all.Members.AddRange( data.Members );
		if ( Children.Count > 0 ) all.Add( "children", Kv3Format.List( Children, x => x.ToKv3() ) );
		return all;
	}

	public override string ToString() => string.IsNullOrEmpty( Name ) ? Kind : $"{Kind} '{Name}'";
}
