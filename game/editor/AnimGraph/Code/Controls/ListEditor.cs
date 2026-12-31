using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class AnimationListAttribute : Attribute;

[CustomEditor( typeof( List<> ), WithAllAttributes = [typeof( AnimationListAttribute )] )]
[CustomEditor( typeof( List<ClipDocument.MorphWeight> ), NamedEditor = "animgraph.morph-weights" )]
internal sealed class ListEditor : BaseControl
{
	public override bool IsWideMode => true;

	// Restrict this editor to the animation property sheets.
	internal static SerializedProperty Prepare( SerializedProperty property )
	{
		if ( property.PropertyType is not { IsGenericType: true } type || type.GetGenericTypeDefinition() != typeof( List<> ) )
			return property;

		var editable = property.GetCustomizable();
		editable.AddAttribute( new AnimationListAttribute() );
		return editable;
	}

	public override void Rebuild()
	{
		DeleteChildren( true );
		if ( !Property.TryGetAsObject( out var obj ) || obj is not SerializedCollection list ) return;
		Style.FlexGrow = 1;
		Style.MinWidth = 0;
		Style.FlexDirection = FlexDirection.Column;
		Style.RowGap = 3;

		void Change( Action edit )
		{
			Property.Parent.NoteStartEdit( Property );
			edit();
			Property.Parent.NoteFinishEdit( Property );
			if ( IsValid ) Rebuild();
		}

		var index = 0;
		foreach ( var item in list )
		{
			var source = index++;
			var row = Add.Panel( "animation-list-row" );
			row.Style.AlignItems = Align.Center;
			row.AddChild( new ReorderHandle( destination => Change( () =>
			{
				var value = item.GetValue<object>();
				list.RemoveAt( source );
				list.Add( destination, value );
			} ) ) );
			var element = item.GetCustomizable();
			if ( list.ValueType == typeof( string ) && Property.TryGetAttribute<EditorAttribute>( out var editor ) ) element.AddAttribute( editor );
			if ( Property.TryGetAttribute<FilePathAttribute>( out var file ) ) element.AddAttribute( file );
			var control = row.AddChild( CreateFor( element ) );
			control.Style.FlexGrow = 1;
			control.Style.MinWidth = 0;
			row.AddChild( new UI.Button( "", "remove", "animation-action", () => Change( () => list.RemoveAt( source ) ) ) ).Tooltip = "Remove";
		}

		AddChild( new UI.Button( "Add", "add", "animation-add", () => Change( () =>
			list.Add( list.ValueType == typeof( string ) ? "" : Activator.CreateInstance( list.ValueType ) ) ) ) );
	}
}

internal sealed class ReorderHandle : Panel
{
	private readonly Action<int> _move;
	public override bool WantsDrag => true;

	public ReorderHandle( Action<int> move )
	{
		_move = move;
		Add.Icon( "drag_indicator" ).Style.PointerEvents = PointerEvents.None;
		Style.FlexShrink = 0;
		Tooltip = "Drag to reorder";
		Style.Cursor = "ns-resize";
		Style.PointerEvents = PointerEvents.All;
	}

	protected override void OnDragEnd( UI.DragEvent e )
	{
		e.StopPropagation();
		int index = 0;
		foreach ( var row in Parent.Parent.Children )
		{
			if ( row.Children.FirstOrDefault() is ReorderHandle && row.Box.Rect.IsInside( e.ScreenPosition ) )
			{
				if ( row != Parent ) _move( index );
				return;
			}
			++index;
		}
	}
}

[CustomEditor( typeof( Nodes.AndNode.Condition ) )]
internal sealed class AndCondition : BaseControl
{
	public override bool IncludeLabel => false;
	public AndCondition() => Add.Label( "And" );
}
