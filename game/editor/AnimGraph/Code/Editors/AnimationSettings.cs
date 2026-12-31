using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class AnimationSettings : Panel
{
	public AnimationSettings( IAnimationDocument document, bool readOnly, Action<string> commit )
	{
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexShrink = 0;
		var serialized = EditorTypeLibrary.GetSerializedObject( document );
		var editing = false;
		serialized.OnPropertyStartEdit += _ => editing = true;
		serialized.OnPropertyFinishEdit += property =>
		{
			editing = false;
			commit( $"Edit {property.DisplayName}" );
		};
		serialized.OnPropertyChanged += property =>
		{
			if ( !editing ) commit( $"Edit {property.DisplayName}" );
		};

		var properties = serialized.Where( p => p.HasAttribute<PropertyAttribute>() && !p.HasAttribute<HideAttribute>() )
			.Select( ListEditor.Prepare ).ToList();
		BuildSheet( this, properties, readOnly );
	}

	internal static void BuildSheet( Panel parent, List<SerializedProperty> properties, bool readOnly )
	{
		if ( readOnly )
		{
			foreach ( var property in properties )
			{
				var row = parent.Add.Panel();
				row.Add.Label( property.DisplayName ).Style.FlexGrow = 1;
				row.Add.Label( property.GetValue<object>()?.ToString() ?? "" );
			}
			return;
		}
		parent.AddChild( new UI.ControlSheet { Target = properties } );
	}
}
