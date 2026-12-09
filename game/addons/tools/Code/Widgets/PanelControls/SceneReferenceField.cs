using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;

namespace Editor;

/// <summary>
/// A scene reference that can be picked from the scene tree, dragged in or cleared.
/// </summary>
public sealed class SceneReferenceField : Panel
{
	readonly Panel pickerHost;
	readonly Scene scene;
	readonly Type type;
	readonly Action<object> onChanged;
	SceneObjectPicker picker;
	object value;

	/// <summary>
	/// Creates a field for a GameObject or component type. The scene picker opens over <paramref name="pickerHost"/>.
	/// </summary>
	public SceneReferenceField( Panel pickerHost, Scene scene, Type type, object value, Action<object> onChanged )
	{
		this.pickerHost = pickerHost;
		this.scene = scene;
		this.type = type;
		this.value = value;
		this.onChanged = onChanged;

		StyleSheet.Load( "/styles/scenereference.scss" );
		AddClass( "scene-reference" );
		AcceptDrops( this, scene, type, SetValue );
		BuildField();
	}

	void BuildField()
	{
		DeleteChildren( true );
		var go = value is Component component ? component.GameObject : value as GameObject;
		var assigned = go.IsValid();
		var field = AddChild( new PanelButton( assigned ? go.Name : "Select target", value is Component ? "extension" : "view_in_ar", "target-field", Choose ) );
		field.SetClass( "unassigned", !assigned );
		field.Tooltip = assigned ? $"Change target ({go.Name})" : "Choose a scene target";

		if ( assigned )
		{
			var clear = AddChild( new PanelButton( null, "close", "iconbutton compact", () => SetValue( null ) ) );
			clear.Tooltip = "Clear scene target";
		}
		else
		{
			field.Add.Icon( "unfold_more", "target-picker-icon" );
		}
	}

	void SetValue( object target )
	{
		value = target;
		BuildField();
		onChanged( value );
	}

	void Choose()
	{
		if ( !scene.IsValid() || type is null || picker.IsValid() ) return;
		picker = new SceneObjectPicker( pickerHost, scene, type, SetValue, value );
	}

	/// <summary>
	/// Closes the picker if its field is removed while browsing.
	/// </summary>
	public override void OnDeleted()
	{
		picker?.Delete( true );
		base.OnDeleted();
	}

	/// <summary>
	/// Accepts hierarchy and Inspector drops on a panel. Pass <see cref="object"/> to accept either a GameObject or a component.
	/// The panel has the drop-target class while a compatible reference hovers over it.
	/// </summary>
	public static void AcceptDrops( Panel panel, Scene scene, Type type, Action<object> onDrop )
	{
		panel.AddEventListener( "ondrop", e =>
		{
			if ( e is not DropEvent drop || !scene.IsValid() || type is null || !Guid.TryParse( drop.Text, out var id ) ) return;

			var target = ResolveDrop( scene, id, type );
			if ( target is null ) return;

			// The Inspector and hierarchy both offer a move drag.
			drop.Action = Sandbox.UI.DropAction.Move;
			drop.StopPropagation();
			panel.SetClass( "drop-target", !drop.IsDrop );
			if ( drop.IsDrop ) onDrop( target );
		} );
		panel.AddEventListener( "ondragleave", () => panel.RemoveClass( "drop-target" ) );
	}

	static object ResolveDrop( Scene scene, Guid id, Type type )
	{
		var component = scene.Directory.FindComponentByGuid( id );
		if ( component.IsValid() )
			return type.IsInstanceOfType( component ) ? component : null;

		var go = scene.Directory.FindByGuid( id );
		if ( !go.IsValid() || go.Scene != scene ) return null;
		return type.IsInstanceOfType( go ) ? go : go.Components.Get( type, FindMode.EverythingInSelf );
	}
}
