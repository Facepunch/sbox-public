using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

public sealed partial class Window
{
	internal void EditFrames( Sprite.Frame[] frames )
	{
		var dialog = new AssetDialog( timeline, frames.Length == 1 ? "Edit Frame" : $"Edit {frames.Length} Frames" );
		dialog.Choice( "Done", isDefault: true );
		AddTexturePicker( dialog, frames );
		var events = dialog.Body.Add.Panel( "frame-events" );
		void Refresh() => BuildEvents( events, frames, Refresh );
		Refresh();
		dialog.Body.AddChild( new UI.Button( "Add Event", "add", "flatbutton", () =>
		{
			foreach ( var frame in frames ) frame.BroadcastMessages.Add( new() );
			Record( "Add Frame Event" );
			Refresh();
		} ) );
	}

	private void AddTexturePicker( AssetDialog dialog, Sprite.Frame[] frames )
	{
		var selection = new MultiSerializedObject();
		foreach ( var frame in frames ) selection.Add( frame.GetSerialized() );
		selection.Rebuild();
		var texture = selection.GetProperty( nameof( Sprite.Frame.Texture ) );
		var row = dialog.Body.Add.Panel( "frame-texture" );
		var thumbnail = row.AddChild<UI.Image>();
		var choose = row.AddChild( new UI.Button( "Choose Texture...", "image", "flatbutton", () => TexturePickerWindow.Open( dialog, texture ) ) );
		row.AddChild( new UI.Button( "Clear", "close", "flatbutton", () => texture.SetValue( Texture.Transparent ) ) );
		void UpdateTexture()
		{
			thumbnail.Texture = texture.IsMultipleDifferentValues ? null : texture.GetValue<Texture>();
			thumbnail.Tooltip = texture.IsMultipleDifferentValues ? "Multiple textures" : thumbnail.Texture?.ResourcePath;
			choose.Text = texture.IsMultipleDifferentValues ? "Replace Textures..." : "Choose Texture...";
		}
		UpdateTexture();
		selection.OnPropertyChanged += _ =>
		{
			if ( !dialog.IsValid ) return;
			UpdateTexture();
			Record( "Change Frame Texture", true );
		};
	}

	private void BuildEvents( Panel events, Sprite.Frame[] frames, Action refresh )
	{
		events.DeleteChildren( true );
		events.Add.Label( "Broadcast Events", "asset-section" );
		int count = frames.Min( frame => frame.BroadcastMessages.Count );
		if ( frames.Any( frame => frame.BroadcastMessages.Count != count ) )
			events.Add.Label( "Only events shared by all selected frames are shown.", "message" );

		for ( int i = 0; i < count; ++i )
		{
			int index = i;
			var group = events.Add.Panel( "frame-event" );
			var shared = new MultiSerializedObject();
			foreach ( var frame in frames ) shared.Add( frame.BroadcastMessages[i].GetSerialized() );
			shared.Rebuild();
			var type = shared.GetProperty( nameof( Sprite.BroadcastEvent.Type ) );
			var heading = group.Add.Panel( "event-heading" );
			heading.AddChild( BaseControl.CreateFor( type ) );
			heading.AddChild( new UI.Button( "", "delete", "iconbutton", () =>
			{
				foreach ( var frame in frames ) frame.BroadcastMessages.RemoveAt( index );
				Record( "Remove Frame Event" );
				refresh();
			} ) ).Tooltip = "Remove event";

			if ( type.IsMultipleDifferentValues )
				group.Add.Label( "Multiple event types", "message" );
			else if ( type.GetValue<Sprite.BroadcastEventType>() == Sprite.BroadcastEventType.CustomMessage )
			{
				var message = shared.GetProperty( nameof( Sprite.BroadcastEvent.Message ) );
				group.AddChild( BaseControl.CreateFor( message ) ).Tooltip = "Message sent by the sprite renderer";
			}
			else AddEventAsset( group, shared, frames[0].BroadcastMessages[i] );

			shared.OnPropertyChanged += property =>
			{
				if ( !group.IsValid ) return;
				bool typing = property.Name == nameof( Sprite.BroadcastEvent.Message );
				Record( "Change Frame Event", typing );
				if ( !typing ) refresh();
			};
		}
	}

	private void AddEventAsset( Panel group, SerializedObject shared, Sprite.BroadcastEvent item )
	{
		bool sound = item.Type == Sprite.BroadcastEventType.PlaySound;
		var property = shared.GetProperty( sound ? nameof( Sprite.BroadcastEvent.Sound ) : nameof( Sprite.BroadcastEvent.Prefab ) );
		var label = property.IsMultipleDifferentValues ? "Multiple values" : item.ToString();
		var picker = group.Add.Panel( "event-heading" );
		picker.AddChild( new UI.Button( label, sound ? "volume_up" : "library_add", "flatbutton", async () =>
		{
			var host = PanelWindow.FromPanel( group );
			var path = await host.PickOpenFile( Project.Current.GetAssetsPath(), sound ? "Sound events|sound" : "Prefabs|prefab" );
			if ( !group.IsValid || string.IsNullOrEmpty( path ) ) return;
			var resource = AssetSystem.FindByPath( path );
			if ( sound && resource?.LoadResource<SoundEvent>() is { } clip ) property.SetValue( clip );
			else if ( !sound && resource != null && GameObject.GetPrefab( resource.RelativePath ) is { } prefab ) property.SetValue( prefab );
			else ShowError( "Choose a valid asset in a mounted folder." );
		} ) );
		picker.AddChild( new UI.Button( "", "close", "iconbutton", () =>
		{
			if ( sound ) property.SetValue<SoundEvent>( null );
			else property.SetValue<GameObject>( null );
		} ) ).Tooltip = "Clear asset";
	}
}
