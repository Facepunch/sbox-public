using Borealis.Slang;
using Sandbox.UI;
using System;
using System.Globalization;

namespace Editor;

public sealed partial class MaterialSheet
{
	sealed class RectAssetPathAttribute : AssetPathAttribute
	{
		public override string AssetTypeExtension => "rect";
	}

	IEnumerable<string> AttributeNames() => VmatText.Parse( Session.Document.Text ).Material.Entries
		.Where( x => string.Equals( x.Key, "Attributes", StringComparison.OrdinalIgnoreCase ) && x.Block is not null )
		.SelectMany( x => x.Block.Entries ).Where( x => x.Block is null ).Select( x => x.Key );

	string AttributeKey() => string.Join( "|", AttributeNames() ) + "|" + Session.Document.Get( "PhysicsSurfaceProperties", "SystemAttributes" );

	void SetAttribute( string name, string value, string block )
	{
		Session.EndUndoGroup();
		Session.Document.Set( name, value, block );
	}

	void AddAttributes()
	{
		var group = Group( "Material Attributes", true );
		var surface = Session.Document.Get( "PhysicsSurfaceProperties", "SystemAttributes" ) ?? "default";
		Take( $"surface|{surface}", group.Body, () =>
		{
			var line = group.Body.AddChild<Panel>( "feature" );
			line.AddChild<Sandbox.UI.Label>( "title" ).Text = "Physics Surface";
			var dropdown = line.AddChild<DropDown>();
			foreach ( var name in ResourceLibrary.GetAll<Surface>().Select( x => x.PhysicsName ).Append( "default" ).Append( surface ).Distinct().Order() )
				dropdown.Options.Add( new Sandbox.UI.Option( name, name ) );
			dropdown.Value = surface;
			dropdown.ValueChanged = value => SetAttribute( "PhysicsSurfaceProperties", value == "default" ? null : value, "SystemAttributes" );
			return line;
		} );

		foreach ( var dimension in new[] { "Width", "Height" } )
		{
			var name = "WorldMapping" + dimension;
			Row( group, name, () => Property<int>( name, "World Mapping " + dimension, "Mapping size in world units. Zero uses the texture's default.",
				() => int.TryParse( Session.Document.Get( name, "SystemAttributes" ), out var value ) ? value : 0,
				value => SetAttribute( name, value <= 0 ? null : value.ToString( CultureInfo.InvariantCulture ), "SystemAttributes" ) ) );
		}

		Row( group, "SubrectDefinition", () => Property<string>( "SubrectDefinition", "Rectangle Definition", "Subrectangle definition file used by mapping tools.",
			() => Session.Document.Get( "SubrectDefinition", "ToolAttributes" ) ?? "",
			value => SetAttribute( "SubrectDefinition", string.IsNullOrWhiteSpace( value ) ? null : value, "ToolAttributes" ), new RectAssetPathAttribute() ) );

		foreach ( var attribute in Session.Schema?.Attributes ?? [] )
		{
			if ( Session.Document.Get( attribute.Name, "Attributes" ) is not null ) continue;
			var value = string.Join( ", ", (attribute.Value ?? []).Select( x => x.ToString( CultureInfo.InvariantCulture ) ) );
			Take( $"shader-attribute|{attribute.Name}|{value}", group.Body, () =>
			{
				var line = group.Body.AddChild<Panel>( "feature" );
				line.AddChild<Sandbox.UI.Label>( "title" ).Text = attribute.Name;
				line.AddChild<Sandbox.UI.Label>().Text = value;
				line.Tooltip = "Declared by the shader for these features";
				return line;
			} );
		}

		foreach ( var name in AttributeNames() )
		{
			var row = Row( group, "attribute|" + name, () => Property<string>( name, name, "Custom material attribute",
				() => Session.Document.Get( name, "Attributes" ) ?? "", value => SetAttribute( name, value, "Attributes" ) ) );
			Take( "remove-attribute|" + name, row, () =>
			{
				var remove = row.AddChild<Sandbox.UI.Label>( "attribute-action" );
				remove.Text = "×";
				remove.Tooltip = "Remove " + name;
				remove.AddEventListener( "onclick", () => SetAttribute( name, null, "Attributes" ) );
				return remove;
			} );
		}

		Take( "add-attribute", group.Body, () =>
		{
			var line = group.Body.AddChild<Panel>( "attribute-add" );
			var name = line.AddChild<Sandbox.UI.TextEntry>();
			name.Placeholder = "New attribute name";
			var add = line.AddChild<Sandbox.UI.Label>( "attribute-action" );
			add.Text = "Add";
			add.AddEventListener( "onclick", () =>
			{
				var key = name.Text.Trim();
				if ( key.Length == 0 || Session.Document.Get( key, "Attributes" ) is not null ) return;
				SetAttribute( key, "", "Attributes" );
				name.Text = "";
			} );
			return line;
		} );
	}
}
