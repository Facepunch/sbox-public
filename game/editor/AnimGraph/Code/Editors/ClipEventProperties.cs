using Sandbox.UI;
using Sandbox.UI.Construct;
using Sandbox.Internal;

namespace Editor.AnimGraph;

internal sealed class ClipEventProperties : Panel
{
	public Action Edited { get; set; }
	public Action<float> Scrubbed { get; set; }
	public int FrameCount { get; set; }

	private ClipDocument.Event _item;
	private string _eventClass;
	private bool _readOnly;
	private Action _commit;

	public ClipEventProperties()
	{
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexGrow = 1;
		Style.Overflow = OverflowMode.Scroll;
		Style.Padding = 6;
		SetEvent( null, null, true );
	}

	public void SetEvent( ClipDocument.Event item, string eventClass, bool readOnly )
	{
		CommitEdit();
		_item = item;
		_eventClass = eventClass;
		_readOnly = readOnly;
		BuildEditor();
	}

	public void CommitEdit()
	{
		if ( IsValid ) Descendants.FirstOrDefault( child => child.HasFocus )?.Blur();
		_commit?.Invoke();
	}

	private void BuildEditor()
	{
		DeleteChildren( true );
		_commit = null;
		if ( _item is null )
		{
			Add.Label( "Select an event in the timeline to edit its properties." );
			return;
		}

		var item = _item;
		var readOnly = _readOnly;
		var serialized = item.GetSerialized();
		var before = item.Json.ToJsonString();
		var editing = false;
		var rebuild = false;
		void Commit()
		{
			var after = item.Json.ToJsonString();
			if ( readOnly || after == before )
				return;

			before = after;
			Edited?.Invoke();
		}
		void Finish()
		{
			Commit();
			if ( !rebuild )
				return;

			rebuild = false;
			BuildEditor();
		}
		_commit = Commit;
		serialized.OnPropertyStartEdit += _ => editing = true;
		serialized.OnPropertyFinishEdit += _ =>
		{
			editing = false;
			Finish();
		};
		serialized.OnPropertyChanged += _ =>
		{
			if ( !editing )
				Finish();
		};

		var last = MathF.Max( FrameCount - 1, 0 );
		var frames = EditorTypeLibrary.CreateProperty( "Frames", () => new Vector2( item.StartFrame, item.EndFrame ), value =>
		{
			if ( readOnly )
				return;

			var start = item.StartFrame;
			item.StartFrame = value.x.Clamp( 0, last );
			item.DurationFrames = value.y.Clamp( item.StartFrame, last ) - item.StartFrame;
			if ( last > 0 )
				Scrubbed?.Invoke( (start == item.StartFrame ? item.EndFrame : item.StartFrame) / last );
		}, [new EditorAttribute( "animgraph.frame-range" ), new EventFramesAttribute( FrameCount )], serialized );

		var fields = new List<SerializedProperty>();
		if ( item.IsTypedEvent )
		{
			var type = EditorTypeLibrary.CreateProperty( "Type", () => item.DataType?.FullName ?? item.DataTypeName, name =>
			{
				if ( readOnly || name == (item.DataType?.FullName ?? item.DataTypeName) )
					return;

				var description = EditorTypeLibrary.GetType<Sandbox.Animation.AnimationEvent>( name );
				var data = description?.Create<Sandbox.Animation.AnimationEvent>()
					?? throw new InvalidOperationException( $"Couldn't create animation event '{name}'." );
				item.Data = new( data );
				rebuild = true;
			}, [new EditorAttribute( "animgraph.event-type" )], serialized );
			fields.Add( type );
			fields.Add( frames );
			var data = item.Data;
			if ( data.HasValue )
			{
				var payload = data.Value.GetSerialized();
				payload.ParentProperty = EditorTypeLibrary.CreateProperty( "Data", () => data.Value, value =>
				{
					if ( !readOnly )
						item.Data = new( value );
				}, parent: serialized );
				fields.AddRange( payload );
			}
			else
				Add.Label( string.IsNullOrEmpty( item.DataTypeName )
					? "Select an event type to edit its properties."
					: $"'{item.DataTypeName}' is unavailable. Its saved payload is preserved." );
		}
		else
		{
			var payload = ClipEventTypes.PayloadProperty( _eventClass ) is { } name ? serialized.GetProperty( name ) : null;
			if ( payload is not null )
				fields.Add( payload );
			fields.Add( frames );
		}

		if ( _eventClass == ClipEventTypes.Generic )
			fields.Add( serialized.GetProperty( nameof( ClipDocument.Event.FireDuringTransitions ) ) );

		AnimationSettings.BuildSheet( this, fields.Select( ListEditor.Prepare ).ToList(), readOnly );
	}
}

[CustomEditor( typeof( string ), NamedEditor = "animgraph.event-type" )]
internal sealed class ClipEventTypeControl : PropertyPicker
{
	protected override string DisplayValue => Property.GetValue<string>() is { Length: > 0 } name
		? EditorTypeLibrary.GetType<Sandbox.Animation.AnimationEvent>( name )?.Title ?? $"{name} (unavailable)" : "Select event type...";

	protected override void Open()
	{
		Choose( "Select event type", EditorTypeLibrary.GetTypes( typeof( Sandbox.Animation.AnimationEvent ) )
			.Where( type => !type.IsAbstract && !type.TargetType.ContainsGenericParameters )
			.OrderBy( type => type.Title )
			.Select( type => new ChoicePopup.Choice( type.Title, type.Icon, type.FullName, () => Commit( type.FullName ) ) ) );
	}
}
