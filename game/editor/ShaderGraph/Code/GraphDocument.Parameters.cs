using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	private static int NumericWidth( GraphNode model )
	{
		var width = NodeCatalog.Find( model.Kind )?.ConstantWidth ?? 0;
		if ( width == 0 )
			throw GraphCompileException.At( model.Id, "UI", "Choose a numeric constant." );
		if ( model.HasInvalidUi )
			throw GraphCompileException.At( model.Id, "UI", "The parameter's UI settings are unreadable." );
		return width;
	}

	public void SetParameterStep( GraphNode model, float step )
	{
		if ( model.IsIntegerConstant )
			throw GraphCompileException.At( model.Id, "Step", "Integer parameters always step by one." );
		if ( model.Kind != "SubgraphInput" ) NumericWidth( model );
		else if ( FunctionGraph.Kind( model.Declaration.Type ) != NumberKind.Float || model.HasInvalidUi )
			throw GraphCompileException.At( model.Id, "Step", "Choose a floating-point function input." );
		if ( !float.IsFinite( step ) || step < 0 )
			throw GraphCompileException.At( model.Id, "Step", "Enter a positive editing step, or zero for the default." );
		if ( model.ParameterStep != step ) model.SetStyle( this, model.Style with { Step = step } );
	}

	internal void SetParameterControl( GraphNode model, NumericControl control, float? minimum = null, float? maximum = null, string axis = null )
	{
		var width = NumericWidth( model );
		if ( !Enum.IsDefined( control ) || control == NumericControl.Color && (width < 3 || model.IsIntegerConstant) )
			throw GraphCompileException.At( model.Id, "UI", "Use Auto or Slider. Color requires three or four floating-point components." );
		bool hasLimits = minimum.HasValue || maximum.HasValue;
		if ( axis != null && !hasLimits )
			throw GraphCompileException.At( model.Id, "Min", "Supply a minimum or maximum for the selected axis." );
		if ( control != NumericControl.Slider && hasLimits )
			throw GraphCompileException.At( model.Id, "UI", "Choose Slider to set a range." );

		var style = model.Style;
		if ( model.ControlType != control ) style = style with { Control = control };
		if ( control == NumericControl.Slider && (hasLimits || !model.HasParameterRange) )
			style = style with { Limits = SliderLimits( model, width, minimum, maximum, axis ) };
		model.SetStyle( this, style );
	}

	// Validate every axis before publishing one immutable set of bounds to history and the compiler.
	private static float[] SliderLimits( GraphNode model, int width, float? minimum, float? maximum, string axis )
	{
		const string axes = "XYZW";
		int component = axis == null ? -1 : axes.IndexOf( axis, StringComparison.OrdinalIgnoreCase );
		if ( axis != null && (axis.Length != 1 || component < 0 || component >= width) )
			throw GraphCompileException.At( model.Id, "UI", $"Choose a single axis from {axes[..width]}." );

		Span<float> limits = stackalloc float[2 * width];
		bool changed = !model.HasParameterRange;
		for ( int i = 0; i < width; i++ )
		{
			var previous = model.SliderRange( width, i );
			bool edit = component == -1 || component == i;
			var min = edit ? minimum ?? previous?.x : previous?.x;
			var max = edit ? maximum ?? previous?.y : previous?.y;
			if ( min == null || max == null )
				throw GraphCompileException.At( model.Id, "Min", "Supply both limits to repair invalid bounds." );
			if ( model.IsIntegerConstant && !ShaderInput.ValidIntegers( [min.Value, max.Value] ) )
				throw GraphCompileException.At( model.Id, "Min", "Use whole numbers for integer slider limits." );
			if ( min >= max || !float.IsFinite( max.Value - min.Value ) )
			{
				var label = width == 1 ? "the slider" : $"the {axes[i]} slider";
				throw GraphCompileException.At( model.Id, maximum.HasValue ? "Max" : "Min", $"Set a finite range for {label} with the minimum below the maximum." );
			}
			limits[i] = min.Value;
			limits[width + i] = max.Value;
			changed |= previous?.x != min || previous?.y != max;
		}
		return changed ? limits.ToArray() : model.Style.Limits;
	}

	private static void RequireMaterialParameter( GraphNode model )
	{
		if ( !model.SupportsMaterialSettings )
			throw GraphCompileException.At( model.Id, "UI", "Choose a material parameter or texture." );
	}

	internal void RepairMaterialSettings( GraphNode model )
	{
		RequireMaterialParameter( model );
		model.RepairMaterialSettings( this );
	}

	/// <summary>Change only the requested material editor fields. Keep imported subgroup and sort settings.</summary>
	public void SetMaterialGroup( GraphNode model, string group = null, int? priority = null, int? groupOrder = null )
	{
		RequireMaterialParameter( model );
		if ( model.HasInvalidUi )
			throw GraphCompileException.At( model.Id, "UI", "The parameter's UI settings are unreadable." );

		group = group?.Trim();
		if ( group != null && group != model.ParameterGroup )
		{
			if ( group.IndexOfAny( [',', '/'] ) >= 0 || group.Any( char.IsControl ) )
				throw GraphCompileException.At( model.Id, "UI", "Use a group name without commas, slashes or control characters." );

			var type = NodeCatalog.Find( model.Kind );
			var destination = MaterialSection( model, type, group );
			if ( !StringComparer.OrdinalIgnoreCase.Equals( destination, MaterialSection( model, type, model.ParameterGroup ) ) )
				groupOrder ??= FindGroupOrder( destination );
		}

		model.SetMaterialDetails( this, group, priority, groupOrder: groupOrder );
	}

	private string MaterialSection( GraphNode node, NodeDefinition type, string group )
	{
		if ( Domain == NodeDomain.PostProcess || (type.HasImage ? node.TextureAttribute : node.UsesRenderAttribute) ) return null;
		if ( group.Length > 0 ) return group;
		return type.HasImage ? "Textures" : "Parameters";
	}

	// Use the same first non-zero priority as the Blackboard, including implicit default groups.
	private int FindGroupOrder( string group )
	{
		foreach ( var node in nodes )
		{
			if ( node.Kind == null ) continue;
			var type = NodeCatalog.Find( node.Kind );
			if ( node.BindingName( type ) == null || (IsSubgraph && !type.HasImage) || node.GroupOrder == 0 ) continue;
			if ( StringComparer.OrdinalIgnoreCase.Equals( group, MaterialSection( node, type, node.ParameterGroup ) ) )
				return node.GroupOrder;
		}
		return 0;
	}

	/// <summary>Reference an existing declaration by ID. UVs, switch operands and the sampler belong to each use.</summary>
	internal GraphNode AddReference( string parameter, string group, Vector2 position )
	{
		var owner = FindNode( parameter );
		var type = NodeCatalog.Find( owner.RequireKind() );
		var kind = owner.Kind + "Reference";
		if ( owner.BindingName( type ) == null || NodeCatalog.Find( kind )?.ReferenceKind != owner.Kind )
			throw new ArgumentException( "Choose a named material parameter or texture." );

		var node = CreateNode( kind, group, position );
		node.BindSource( parameter );
		InsertNode( node );
		return node;
	}

	private void CheckReferences( GraphNode owner )
	{
		foreach ( var node in nodes )
			if ( node.ParameterSource == owner.Id )
				throw GraphCompileException.At( node.Id, null, "Remove this reference before clearing the parameter name." );
	}

	internal GraphNode AddParameter( string kind, string group, Vector2 position )
	{
		var name = kind switch
		{
			"Branch" => "Switch", "TextureSampler" => "Texture", "TextureCube" => "Cubemap", "Texture3D" => "Volume",
			"Texture2DArray" => "TextureArray", _ => kind
		};
		var keys = NamedParameters().Select( p => p.Key ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var node = AddNode( kind, group, position );
		SetMaterialParameter( node, UniqueName( name, keys ), false );
		return node;
	}

	internal sealed record NamedParameter( string Node, string Kind, string Name, string Key,
		string Binding, string Group, int Priority )
	{
		internal bool InSameSection( NamedParameter other ) => Binding == other.Binding &&
			string.Equals( Group, other.Group, StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>List declarations in this document, including unconnected nodes. Never load callees or compile to browse parameters.</summary>
	internal List<NamedParameter> NamedParameters()
	{
		var result = new List<NamedParameter>();
		Dictionary<string, int> groupOrder = null;
		foreach ( var node in nodes )
		{
			if ( node.Kind == "SubgraphInput" )
			{
				var input = node.Declaration;
				result.Add( new( node.Id, node.Kind, input.DisplayName ?? "Unnamed input", input.Name, "Function input", null, input.Order ) );
				continue;
			}

			if ( node.Kind == null ) continue;
			var type = NodeCatalog.Find( node.Kind );
			if ( node.BindingName( type ) is not {} name || (IsSubgraph && !type.HasImage) ) continue;
			var key = type.HasImage ? TextureKey( name ) : MaterialKey( node, name );
			var group = MaterialSection( node, type, node.ParameterGroup );
			// A newly added parameter may not yet carry its group's priority. Sort the whole section together.
			if ( group != null && node.GroupOrder != 0 )
				(groupOrder ??= new( StringComparer.OrdinalIgnoreCase )).TryAdd( group, node.GroupOrder );
			result.Add( new( node.Id, node.Kind, name, key, group == null ? "Render attribute" : "Material",
				group, node.ParameterOrder ) );
		}

		result.Sort( (a, b) =>
		{
			var order = string.CompareOrdinal( a.Binding, b.Binding );
			if ( order == 0 && groupOrder != null && a.Group != null )
				order = groupOrder.GetValueOrDefault( a.Group ).CompareTo( groupOrder.GetValueOrDefault( b.Group ) );
			if ( order == 0 ) order = StringComparer.OrdinalIgnoreCase.Compare( a.Group, b.Group );
			if ( order == 0 ) order = a.Priority.CompareTo( b.Priority );
			return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name );
		} );
		return result;
	}

	/// <summary>Only the destination section needs new priorities. Binding kinds never change on drop.</summary>
	internal void MoveParameter( List<NamedParameter> parameters, NamedParameter source, NamedParameter target, bool after )
	{
		if ( source == target || source.Binding != target.Binding ) return;
		var section = parameters.Where( target.InSameSection ).ToList();
		if ( !MoveRelative( section, source, target, after ) ) return;

		for ( int i = 0; i < section.Count; i++ )
		{
			var node = FindNode( section[i].Node );
			if ( node.Kind == "SubgraphInput" ) node.SetInputOrder( this, i );
			else if ( section[i] == source && !source.InSameSection( target ) )
				SetMaterialGroup( node, target.Group, i );
			else if ( section[i].Priority != i ) SetMaterialGroup( node, priority: i );
		}
	}

	internal void MoveParameterGroup( List<NamedParameter> parameters, string source, string target, bool after )
	{
		var groups = parameters.Where( p => p.Group != null ).GroupBy( p => p.Group, StringComparer.OrdinalIgnoreCase ).ToList();
		var moving = groups.First( group => StringComparer.OrdinalIgnoreCase.Equals( group.Key, source ) );
		var destination = groups.First( group => StringComparer.OrdinalIgnoreCase.Equals( group.Key, target ) );
		if ( !MoveRelative( groups, moving, destination, after ) ) return;

		for ( int i = 0; i < groups.Count; i++ )
			foreach ( var item in groups[i] )
			{
				var node = FindNode( item.Node );
				if ( node.GroupOrder != i + 1 ) SetMaterialGroup( node, groupOrder: i + 1 );
			}
	}

	// The source may come from another section. In that case it isn't in the destination list yet.
	private static bool MoveRelative<T>( List<T> items, T source, T target, bool after )
	{
		var old = items.IndexOf( source );
		var index = items.IndexOf( target );
		if ( index < 0 || old == index ) return false;
		if ( after ) index++;
		if ( old >= 0 && old < index ) index--;
		if ( old == index ) return false;
		if ( old >= 0 ) items.RemoveAt( old );
		items.Insert( index, source );
		return true;
	}

	// Explicit attributes keep their authored names. Post-process graphs also expose ordinary
	// material parameters as attributes, using the material key without its shader prefix.
	private static string MaterialKey( GraphNode node, string name )
	{
		if ( node.UsesRenderAttribute ) return name;
		var prefix = ParameterPrefix( node.Kind );
		var field = node.ParameterKey( prefix );
		if ( field.Length <= prefix.Length ) return null;
		var key = field.AsSpan( prefix.Length );
		return key.SequenceEqual( name ) ? name : key.ToString();
	}

	internal static string ParameterPrefix( string kind )
	{
		if ( kind == null ) return null;
		if ( kind is "Branch" or "Boolean" ) return "g_b";
		if ( NodeCatalog.IsIntegerConstant( kind ) ) return "g_n";
		if ( kind == "MultiSwitch" ) return "F_";
		return NodeCatalog.Find( kind )?.ConstantWidth switch { 1 => "g_fl", > 1 => "g_v", _ => null };
	}

	internal static string ParameterKey( string name, string prefix )
	{
		// Legacy display names may contain spaces or punctuation. Strip them before
		// checking the prefix so "g_fl Gain" and "Gain" keep the same material key.
		Span<char> stem = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
		int count = 0;
		foreach ( var c in name )
			if ( char.IsAsciiLetterOrDigit( c ) || c == '_' ) stem[count++] = c;
		if ( count == 0 ) return "";
		if ( stem[..count].StartsWith( prefix ) ) return count == name.Length ? name : new string( stem[..count] );
		return string.Concat( prefix, stem[..count] );
	}

	private static bool ValidParameterKey( string key, string prefix, bool attribute ) =>
		!string.IsNullOrEmpty( key ) && (attribute || (key.Length > prefix.Length && !char.IsAsciiDigit( key[prefix.Length] )));

	internal static string ValidateParameterKey( GraphNode node, string key, string prefix, bool attribute )
	{
		if ( !ValidParameterKey( key, prefix, attribute ) )
			throw GraphCompileException.At( node.Id, "Name", "Give the parameter a name, starting with a letter or underscore for a material property." );
		return key;
	}

	internal static string TextureKey( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) ) return null;
		return name.Replace( " ", "" );
	}

	private static bool ValidTextureKey( string name )
	{
		if ( string.IsNullOrEmpty( name ) || char.IsAsciiDigit( name[0] ) ) return false;
		foreach ( var c in name )
			if ( !char.IsAsciiLetterOrDigit( c ) && c != '_' ) return false;
		return true;
	}

	internal static void CheckTextureKey( GraphNode node, string name )
	{
		if ( name == null ) return;
		if ( !ValidTextureKey( name ) )
			throw GraphCompileException.At( node.Id, "Name", "Choose a texture name with letters, digits or underscores, starting with a letter or underscore." );
	}

	// Pasting a declaration beside its owner creates another use. Wires follow the new node,
	// but any references copied with it must still point at the original declaration.
	private HashSet<string> SharePastedParameters( JsonObject[] copies )
	{
		HashSet<string> shared = null;
		for ( int i = 0; i < copies.Length; i++ )
		{
			var data = copies[i];
			if ( data["SharedId"] != null ) continue;
			var id = Required( data, "Identifier" );
			if ( !byId.TryGetValue( id, out var owner ) || owner.Kind != (string)data["_class"] ) continue;

			var type = NodeCatalog.Find( owner.Kind );
			if ( owner.BindingName( type ) == null || GraphNode.Read( data ).BindingName( type ) == null ) continue;
			var reference = NodeCatalog.Find( owner.Kind + "Reference" );
			if ( reference?.ReferenceKind != owner.Kind ) continue;

			// Only layout, inputs and sampler settings belong to an individual use.
			var use = new JsonObject { ["_class"] = reference.Name, ["Identifier"] = id, ["ParameterSource"] = id };
			void Move( string key )
			{
				if ( data.Remove( key, out var value ) ) use[key] = value;
			}
			Move( ParentKey );
			Move( "Position" );
			Move( "Title" );
			Move( GraphNode.WireLayoutField );
			Move( "Sampler" );
			foreach ( var port in reference.Inputs )
			{
				Move( port );
				Move( reference.Parameter( port )?.StorageKey ?? NodeCatalog.DefaultKey( port ) );
			}
			copies[i] = use;
			(shared ??= new()).Add( id );
		}
		return shared;
	}

	// Reserve incoming names too, so renaming a collision cannot take another pasted node's name.
	private void PreparePastedBindings( IEnumerable<JsonObject> copies )
	{
		static (JsonObject Settings, string Key, string Prefix) Binding( JsonObject node )
		{
			if ( node["Name"]?.ToString() is { Length: > 0 } name && ParameterPrefix( (string)node["_class"] ) is {} prefix )
			{
				var key = ParameterKey( name, prefix );
				if ( key.Length > 0 ) return (node, key, name.StartsWith( prefix, StringComparison.Ordinal ) ? "" : prefix);
			}
			if ( node["UI"] is JsonObject ui && TextureKey( ui["Name"]?.ToString() ) is {} texture &&
				NodeCatalog.Find( (string)node["_class"] )?.HasImage == true )
				return (ui, "Texture_" + texture, "Texture_");
			return default;
		}

		var incoming = copies.Where( n => n["SharedId"] == null ).Select( Binding ).Where( b => b.Settings != null ).ToArray();
		if ( incoming.Length == 0 ) return;
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var node in nodes )
		{
			if ( node.Kind == null ) continue;
			if ( ParameterPrefix( node.Kind ) is {} prefix && node.ParameterName.Length > 0 )
				used.Add( node.ParameterKey( prefix ) );
			else if ( NodeCatalog.Find( node.Kind )?.HasImage == true && TextureKey( node.TextureName ) is {} texture )
				used.Add( "Texture_" + texture );
		}
		var reserved = incoming.Select( b => b.Key ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var (settings, key, prefix) in incoming )
		{
			var next = UniqueName( key, used, reserved );
			if ( next != key ) settings["Name"] = next[prefix.Length..];
		}
	}

	internal static string NormalizeSuffix( string text )
	{
		var value = text?.Trim() ?? "";
		return (value.StartsWith( '_' ) ? value[1..] : value).ToLowerInvariant();
	}

	internal static void CheckTextureSuffix( GraphNode node, string suffix )
	{
		if ( suffix.Any( c => !(char.IsLetterOrDigit( c ) || c is '_' or '-' or '.' or ' ') ) )
			throw GraphCompileException.At( node.Id, "FileSuffix", "Use letters, digits, spaces, dots, underscores or hyphens for the filename suffix." );
	}

	public void SetTextureDefault( GraphNode node, Color color )
	{
		RequireTexture( node, "DefaultColor" );
		node.SetTextureDefault( this, color );
	}

	public void SetTextureSuffix( GraphNode node, string suffix )
	{
		RequireTexture( node, "FileSuffix" );
		var value = NormalizeSuffix( suffix );
		CheckTextureSuffix( node, value );
		node.SetMaterialDetails( this, suffix: value );
	}

	public void SetTextureName( GraphNode node, string name, bool? attribute = null, BatchKeys batch = null )
	{
		if ( Describe( node )?.HasImage != true ) throw new ArgumentException( "Choose a texture node." );
		var key = TextureKey( name );
		if ( key == null )
		{
			CheckReferences( node );
			if ( IsSubgraph && node.SelectedIndex( SurfaceCompiler.SourceChoice ) is (int)TextureSource.Caller or (int)TextureSource.Input )
				throw GraphCompileException.At( node.Id, "Name", "Set Texture Source to Local before clearing the name." );
		}
		CheckTextureKey( node, key );
		var useAttribute = attribute ?? (key != null && node.TextureAttribute);

		// External functions can introduce more texture names. In that case the compiler
		// must recheck them before dismissing any previous collision diagnostic.
		var previous = History.Recording && useAttribute == node.TextureAttribute && !HasFunctionCalls ? TextureKey( node.TextureName ) : null;
		CheckUniqueKey( node, key, ValidTextureKey( previous ) ? previous : null, null, batch );

		var joining = key != null && !useAttribute && (node.TextureAttribute || string.IsNullOrWhiteSpace( node.TextureName ));
		node.SetTextureBinding( this, key, useAttribute );
		if ( joining ) InheritGroupOrder( node );
	}

	// Newly named constants, switches and textures join the same group as Blackboard additions.
	private void InheritGroupOrder( GraphNode node )
	{
		if ( node.HasInvalidUi || node.GroupOrder != 0 ) return;
		var type = NodeCatalog.Find( node.Kind );
		if ( MaterialSection( node, type, node.ParameterGroup ) is not {} group ) return;
		var order = FindGroupOrder( group );
		if ( order != 0 ) SetMaterialGroup( node, groupOrder: order );
	}

	private void RequireTexture( GraphNode node, string socket )
	{
		if ( Describe( node )?.HasImage != true ) throw new ArgumentException( "Choose a texture node." );
		if ( node.HasInvalidUi )
			throw GraphCompileException.At( node.Id, socket, "Reset the unreadable texture settings before editing this texture." );
	}

	// Switching a binding in place cannot introduce a name collision. Validate only
	// the target syntax so changing an entire selection stays linear.
	internal void SetParameterAttribute( GraphNode model, bool attribute )
	{
		if ( NodeCatalog.Find( model.Kind )?.HasImage == true )
		{
			RequireTexture( model, "Name" );
			// An explicit legacy read space can change the shader's texture declaration.
			model.SetTextureBinding( this, model.TextureName, attribute, model.SrgbRead == null ? SurfaceCompiler.TextureProcessor.Name : null );
			return;
		}
		if ( model.Kind == "MultiSwitch" && attribute ) throw new ArgumentException( "Multi Switch is a material feature." );
		if ( model.UsesRenderAttribute == attribute ) return;
		var prefix = ParameterPrefix( model.Kind );
		ValidateParameterKey( model, model.ParameterKey( prefix ), prefix, attribute );
		model.SetBinding( this, model.ParameterName, attribute );
	}

	public void SetMaterialParameter( GraphNode model, string name, bool attribute, BatchKeys batch = null )
	{
		if ( NodeCatalog.Find( model.Kind )?.HasImage == true )
		{
			SetTextureName( model, name, attribute, batch );
			return;
		}
		if ( model.Kind == "MultiSwitch" && attribute ) throw new ArgumentException( "Multi Switch is a material feature." );
		var prefix = ParameterPrefix( model.Kind ) ?? throw new ArgumentException( "Choose a numeric constant, texture or switch node." );
		if ( MaterialOutput?.Kind == "FunctionResult" )
			throw new ArgumentException( "Expose a function input and bind the material parameter in its calling graph." );
		if ( string.IsNullOrWhiteSpace( name ) ) name = null;
		if ( name == null ) CheckReferences( model );
		// Removing a material switch reconnects its saved comparison operands.
		if ( name == null && model.Kind == "Branch" && !string.IsNullOrWhiteSpace( model.ParameterName ) )
		{
			CheckInputs( model, ["A", "B"], Domain, FeedsVertex( model.Id, "True" ) );
		}
		var key = name == null ? null : ValidateParameterKey( model, ParameterKey( name, prefix ), prefix, attribute );
		var previous = model.UsesRenderAttribute == attribute && History.Recording ? model.ParameterKey( prefix ) : null;
		CheckUniqueKey( model, key, ValidParameterKey( previous, prefix, attribute ) ? previous : null, prefix, batch );
		var joining = name != null && !attribute && (model.UsesRenderAttribute || string.IsNullOrWhiteSpace( model.ParameterName ));
		model.SetBinding( this, name, name == null ? null : attribute );
		if ( joining ) InheritGroupOrder( model );
	}

	private static string ExistingKey( GraphNode node, string prefix )
	{
		if ( node.Kind == null ) return null;
		if ( prefix == null ) return NodeCatalog.Find( node.Kind )?.HasImage == true ? TextureKey( node.TextureName ) : null;
		return ParameterPrefix( node.Kind ) == prefix && node.ParameterName.Length > 0 ? node.ParameterKey( prefix ) : null;
	}

	// Index each kind of binding once per batch. Skip names the batch replaces so
	// swapping two names works in either order. Each edited node reserves its final key.
	internal sealed class BatchKeys( GraphDocument document, Func<string, bool> replacing )
	{
		private readonly Dictionary<string, HashSet<string>> keys = new();

		internal bool Add( string prefix, string key )
		{
			if ( !keys.TryGetValue( prefix ?? "", out var names ) )
			{
				keys[prefix ?? ""] = names = new( StringComparer.OrdinalIgnoreCase );
				foreach ( var node in document.nodes )
					if ( !replacing( node.Id ) && ExistingKey( node, prefix ) is {} existing ) names.Add( existing );
			}
			return names.Add( key );
		}
	}

	// A valid rename keeps the preview bindings and inspector layout. Check the previous
	// key too, so undoing a repair restores the original diagnostic. Textures have no prefix.
	private void CheckUniqueKey( GraphNode model, string key, string previous, string prefix, BatchKeys batch )
	{
		GraphCompileException Duplicate() => GraphCompileException.At( model.Id, "Name", prefix == null
			? $"Another texture uses '{key}'. Give each texture a unique name."
			: $"Another parameter already uses '{key}'." );

		if ( batch != null )
		{
			if ( key != null && !batch.Add( prefix, key ) ) throw Duplicate();
			return;
		}
		var edit = History.PendingEdit;
		bool rename = previous != null && key != null && edit?.ValueNode == model.Id && !History.HasPendingChanges;
		if ( key != null )
		{
			foreach ( var other in nodes )
			{
				if ( other.SharedId == model.SharedId || ExistingKey( other, prefix ) is not {} candidate ) continue;
				if ( string.Equals( candidate, key, StringComparison.OrdinalIgnoreCase ) ) throw Duplicate();
				if ( rename && string.Equals( candidate, previous, StringComparison.OrdinalIgnoreCase ) ) rename = false;
			}
		}
		if ( edit != null ) edit.IsParameterRename = rename;
	}
}
