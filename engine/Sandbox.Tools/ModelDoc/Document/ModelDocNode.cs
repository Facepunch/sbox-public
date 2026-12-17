using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.ModelDoc.Document;

// A transient view over one _class object in the document's KV3 tree.
public sealed class ModelDocNode
{
	internal ModelDocNode( ModelDocDocument document, Kv3ObjectValue value )
	{
		Document = document;
		Value = value;
	}

	internal ModelDocDocument Document { get; }
	public Kv3ObjectValue Value { get; }
	public string Path => Document.GetNodePath( Value );
	public IReadOnlyList<Kv3Member> Members => Value.Members;

	public IEnumerable<Kv3Member> GetDefaultMembers()
	{
		if ( Schema is null ) yield break;
		foreach ( var attribute in Document.Schema.GetInheritedAttributes( Schema.ClassName ) )
		{
			if ( (attribute.Flags & ModelDocAttributeFlags.NoAutoSerialize) == 0 &&
				ModelDocValue.TryCreateDefault( attribute, out var value ) )
				yield return new Kv3Member( attribute.SerializedName, value );
		}
	}
	public ModelDocNode Parent => Document.GetParent( this );

	public string ClassName
	{
		get
		{
			return Value.Find( "_class" )?.Value is Kv3StringValue classValue
				? classValue.Value
				: "";
		}
	}

	public bool IsKnownClass => Schema is not null;

	public ModelDocNodeSchema Schema
	{
		get
		{
			return Document.Schema.TryGetBySerializedName( ClassName, out var schema )
				? schema
				: null;
		}
	}

	public override bool Equals( object obj ) => obj is ModelDocNode other && ReferenceEquals( other.Value, Value );

	public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( Value );

	public IReadOnlyList<ModelDocNode> Children
	{
		get
		{
			var result = new List<ModelDocNode>();
			var children = GetChildrenValue();
			if ( children is null )
				return result;

			foreach ( var value in children.Values )
			{
				if ( value is Kv3ObjectValue child && child.Find( "_class" )?.Value is Kv3StringValue )
					result.Add( new ModelDocNode( Document, child ) );
			}

			return result;
		}
	}

	// Depth first.
	public IEnumerable<ModelDocNode> SelfAndDescendants()
	{
		yield return this;

		foreach ( var child in Children )
		{
			foreach ( var descendant in child.SelfAndDescendants() )
				yield return descendant;
		}
	}

	// Falls back to the older "node_name".
	public string Name =>
		TryGetMember( "name", out var name ) && name is Kv3StringValue text ? text.Value :
		TryGetMember( "node_name", out var nodeName ) && nodeName is Kv3StringValue nodeText ? nodeText.Value :
		"";

	private static readonly SearchValues<char> s_nameCharacters =
		SearchValues.Create( "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_@" );

	// What the compiler takes for a node's name (ModelDocIsValidUnqualifiedName). It leaves out a node named anything
	// else, and everything under it: a mesh then compiles empty.
	internal static bool IsValidName( string name ) => !name.AsSpan().ContainsAnyExcept( s_nameCharacters );

	// Legacy AnimGraph1 lists and everything under them still compile but are read-only.
	public bool IsLegacyAnimation => ModelDocSchema.LegacyAnimationLists.Contains( ClassName ) || Parent?.IsLegacyAnimation == true;

	public bool TryGetMember( string name, out Kv3Value value )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( name );
		value = Value.Find( name )?.Value;
		return value is not null;
	}

	internal Kv3Value GetMember( string name )
	{
		if ( !TryGetMember( name, out var value ) )
			throw new KeyNotFoundException( $"Node '{Path}' has no member '{name}'." );

		return value;
	}

	// Keeps member order.
	public void SetMember( string name, Kv3Value value )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( name );
		ArgumentNullException.ThrowIfNull( value );
		RequireEditable();

		if ( name == "_class" )
			throw new ModelDocEditException( Path, "Use SetClass to change _class." );

		if ( name == "children" && value is not Kv3ArrayValue )
			throw new ModelDocEditException( Path, "The children member must be an array." );

		// Anything else in a name becomes an underscore, as ModelDocSanitizeName does
		if ( name is "name" or "node_name" && value is Kv3StringValue { Value: var text } && !IsValidName( text ) )
			value = new Kv3StringValue( string.Concat( text.Select( c => s_nameCharacters.Contains( c ) ? c : '_' ) ) );

		if ( TryGetAttribute( Document.Schema, Schema, name, out var attribute ) &&
			!ModelDocValue.IsValueCompatible( attribute, value, out var expected ) )
		{
			throw new ModelDocEditException( Path,
				$"Attribute '{name}' on class '{ClassName}' requires {expected}, not {value.Kind}." );
		}

		var member = Value.Find( name );
		if ( member is null )
			Value.Members.Add( new Kv3Member( name, value.Clone() ) );
		else
			member.Value = value.Clone();

		Document.Validate();
	}

	public bool RemoveMember( string name, bool allOccurrences = false )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( name );
		RequireEditable();

		if ( name == "_class" )
			throw new ModelDocEditException( Path, "A ModelDoc node cannot exist without its _class member." );

		if ( !allOccurrences )
		{
			var index = Value.Members.FindIndex( x => string.Equals( x.Name, name, StringComparison.Ordinal ) );
			if ( index < 0 )
				return false;

			Value.Members.RemoveAt( index );
			Document.Validate();
			return true;
		}

		var removed = false;
		for ( var i = Value.Members.Count - 1; i >= 0; i-- )
		{
			if ( string.Equals( Value.Members[i].Name, name, StringComparison.Ordinal ) )
			{
				Value.Members.RemoveAt( i );
				removed = true;
			}
		}

		if ( removed )
			Document.Validate();

		return removed;
	}

	// Keeps all existing members.
	public void SetClass( string serializedClass )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( serializedClass );
		RequireEditable();
		if ( string.Equals( ClassName, serializedClass, StringComparison.Ordinal ) )
			return;

		if ( ReferenceEquals( Value, Document.RootNode.Value ) )
			throw new ModelDocEditException( Path, "The document root node must remain RootNode." );

		if ( !Document.Schema.TryGetBySerializedName( serializedClass, out var schema ) )
			throw new ModelDocEditException( Path, $"Cannot assign unknown ModelDoc class '{serializedClass}'." );

		Document.ValidateClassAssignment( this, schema );
		Value.Find( "_class" ).Value = new Kv3StringValue( serializedClass );
		Document.Validate();
	}

	// Writes whichever of "name" or "node_name" the node already has.
	public void Rename( string name )
	{
		ArgumentNullException.ThrowIfNull( name );
		if ( TryGetMember( "name", out _ ) )
			SetMember( "name", new Kv3StringValue( name ) );
		else if ( TryGetMember( "node_name", out _ ) )
			SetMember( "node_name", new Kv3StringValue( name ) );
		else
			SetMember( "name", new Kv3StringValue( name ) );
	}

	public void RemoveChild( ModelDocNode child )
	{
		ArgumentNullException.ThrowIfNull( child );
		RequireEditable();
		Document.RequireOwnedNode( child );

		var children = GetChildrenValue();
		if ( children is null )
			throw new ModelDocEditException( Path, $"Node '{child.Path}' is not a child of this node." );

		for ( var i = 0; i < children.Values.Count; i++ )
		{
			if ( !ReferenceEquals( children.Values[i], child.Value ) )
				continue;

			children.Values.RemoveAt( i );
			Document.Validate();
			return;
		}

		throw new ModelDocEditException( Path, $"Node '{child.Path}' is not a direct child of this node." );
	}

	private void RequireEditable()
	{
		Document.RequireOwnedNode( this );
		if ( IsLegacyAnimation )
			throw new ModelDocEditException( Path, "Legacy animation data is read-only. Convert it to clips to edit it." );
	}

	public void Remove()
	{
		var parent = Parent;
		if ( parent is null )
			throw new ModelDocEditException( Path, "The document root node cannot be removed." );

		parent.RemoveChild( this );
	}

	public void Reparent( ModelDocNode newParent, int index = -1 )
	{
		ArgumentNullException.ThrowIfNull( newParent );
		Document.RequireOwnedNode( this );
		Document.RequireOwnedNode( newParent );

		if ( ReferenceEquals( Value, Document.RootNode.Value ) )
			throw new ModelDocEditException( Path, "The document root node cannot be reparented." );
		if ( SelfAndDescendants().Any( x => ReferenceEquals( x.Value, newParent.Value ) ) )
			throw new ModelDocEditException( Path, "A node cannot be reparented to itself or one of its descendants." );
		if ( Schema is null )
			throw new ModelDocEditException( Path, $"Unknown class '{ClassName}' cannot be safely reparented." );

		Document.ValidateExistingPlacement( this, newParent );
		var oldParent = Parent ?? throw new ModelDocEditException( Path, "The node is detached from its parent." );
		var oldChildren = oldParent.GetChildrenValue();
		var oldIndex = oldChildren.Values.FindIndex( value => ReferenceEquals( value, Value ) );
		if ( oldIndex < 0 )
			throw new ModelDocEditException( Path, "The node is detached from its parent." );

		var destinationChildren = newParent.Value.Find( "children" );
		if ( destinationChildren is not null && destinationChildren.Value is not Kv3ArrayValue )
			throw new ModelDocEditException( newParent.Path, "The existing children member is not an array." );

		oldChildren.Values.RemoveAt( oldIndex );
		newParent.AddChildInternal( this, index );
		Document.Validate();
	}

	internal Kv3ArrayValue GetChildrenValue()
	{
		return Value.Find( "children" )?.Value as Kv3ArrayValue;
	}

	internal void AddChildInternal( ModelDocNode child, int index )
	{
		var childrenMember = Value.Find( "children" );
		Kv3ArrayValue children;
		if ( childrenMember is null )
		{
			children = new Kv3ArrayValue();
			Value.Members.Add( new Kv3Member( "children", children ) );
		}
		else if ( childrenMember.Value is Kv3ArrayValue existing )
		{
			children = existing;
		}
		else
		{
			throw new ModelDocEditException( Path, "The existing children member is not an array." );
		}

		if ( index < 0 || index > children.Values.Count )
			children.Values.Add( child.Value );
		else
			children.Values.Insert( index, child.Value );
	}

	// The last declaration wins when a derived class redeclares a base key.
	internal static bool TryGetAttribute( ModelDocSchema schema, ModelDocNodeSchema nodeSchema, string name, out ModelDocAttributeSchema attribute )
	{
		attribute = nodeSchema is null
			? null
			: schema.GetInheritedAttributes( nodeSchema.ClassName ).LastOrDefault( x => string.Equals( x.SerializedName, name, StringComparison.Ordinal ) );
		return attribute is not null;
	}
}
