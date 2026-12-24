using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Choices depend on related assets and graph parameters. Resolve them when the picker opens.</summary>
internal abstract class PropertyPicker : BaseControl
{
	protected readonly UI.Button Button;

	protected PropertyPicker()
	{
		Style.FlexGrow = 1;
		Button = AddChild( new UI.Button( "", "arrow_drop_down", "animation-choice", Open ) );
		Button.Style.FlexGrow = 1;
		Button.Style.MinWidth = 0;
	}

	protected IEnumerable<object> Owners
	{
		get
		{
			for ( var owner = Property.Parent; owner != null; owner = owner.ParentProperty?.Parent )
				foreach ( var target in owner.Targets ?? [] )
					yield return target;
		}
	}

	protected Data Graph => (Owners.OfType<Node>().FirstOrDefault()
		?? Owners.OfType<VariationDataNode.VariationData>().FirstOrDefault()?.Owner)?.Root
		?? Owners.OfType<Parameter>().FirstOrDefault()?.Graph;

	public override void Tick()
	{
		base.Tick();
		if ( Property == null ) return;
		var text = Property.IsMultipleDifferentValues ? "Multiple values" : DisplayValue;
		if ( Button.Text != text ) Button.Text = text;
	}

	protected Model PreviewModel => Property.Parent.Targets.FirstOrDefault() switch
	{
		Data data => data.TargetModel,
		PreviewAttachment attachment => attachment.Model,
		_ => null
	};

	protected virtual string DisplayValue => Property.GetValue<string>() is { Length: > 0 } value ? value : "None";
	protected abstract void Open();

	protected void Commit<T>( T value )
	{
		if ( !Property.IsEditable ) return;
		Property.Parent.NoteStartEdit( Property );
		Property.SetValue( value );
		Property.Parent.NoteFinishEdit( Property );
	}

	protected void Choose( string placeholder, IEnumerable<ChoicePopup.Choice> options )
	{
		var items = options.ToArray();
		if ( items.Length > 16 )
		{
			_ = new ChoicePopup( Button, placeholder, items );
			return;
		}

		var menu = new UI.Menu();
		foreach ( var item in items )
			menu.AddOption( item.Title, item.Icon, item.Choose ).Checked = item.Title == DisplayValue;
		if ( items.Length == 0 ) menu.AddOption( "No choices available" ).Enabled = false;
		menu.Open( Button, UI.Popup.PositionMode.UnderMouse );
	}
}

[CustomEditor( typeof( string ), NamedEditor = "animgraph.bone" )]
internal sealed class BoneControl : PropertyPicker
{
	public override bool SupportsMultiEdit => true;

	protected override void Open()
	{
		var bones = Graph?.TargetModel is { } model ? BoneMaskWeights.GetBones( model )
			: BoneMaskWeights.GetBones( Owners.OfType<SkeletonDocument>().FirstOrDefault()?.SourceSkeleton
				?? Owners.OfType<ClipDocument>().FirstOrDefault()?.SourceSkeleton );
		BonePicker.Open( Button, bones, Property.GetValue<string>(), Commit );
	}
}

[CustomEditor( typeof( string ), NamedEditor = "animgraph.bonemask" )]
internal sealed class BoneMaskControl : PropertyPicker
{
	protected override void Open()
	{
		var path = Graph?.TargetSkeleton;
		var asset = string.IsNullOrEmpty( path ) ? null : AssetSystem.FindByPath( path );
		var skeleton = asset == null ? null : Skeleton.Load( path );
		var menu = new UI.Menu();
		if ( skeleton == null || asset.IsCompileFailed || (asset.HasSourceFile && !asset.IsCompiledAndUpToDate) )
			menu.AddOption( skeleton == null ? "No compiled skeleton" : "Recompile skeleton to update masks", "warning" ).Enabled = false;

		menu.AddOption( "None", "layers_clear", () => Commit( "" ) );
		foreach ( var name in skeleton?.MaskNames ?? [] )
			menu.AddOption( name, "layers", () => Commit( name ) ).Checked = name == DisplayValue;
		menu.Open( Button, UI.Popup.PositionMode.UnderMouse );
	}
}

[CustomEditor( typeof( string ), NamedEditor = "animgraph.options" )]
internal sealed class IdOptionsControl : PropertyPicker
{
	protected override void Open()
	{
		var options = Owners.OfType<Parameter>().FirstOrDefault()?.Options ?? [];
		Choose( "Find ID…", options.Select( option => new ChoicePopup.Choice( option, "label", "", () => Commit( option ) ) ) );
	}
}

[CustomEditor( typeof( string ), NamedEditor = "AnimGraphParameterName" )]
internal sealed class ParameterNameControl : PropertyPicker
{
	protected override void Open()
	{
		var choices = new List<ChoicePopup.Choice>();
		if ( Property.Parent.Targets.FirstOrDefault() is ParameterNode node )
		{
			foreach ( var parameter in node.Root.AllParameters.Where( p => p.Type == node.ParameterType ) )
			{
				choices.Add( new( parameter.Name, AnimParameterUI.Icon( parameter.Type ), "", () =>
				{
					Property.Parent.NoteStartEdit( Property );
					node.ParameterIdentifier = parameter.Identifier;
					Property.SetValue( parameter.Name );
					Property.Parent.NoteFinishEdit( Property );
				} ) );
			}
		}
		else if ( Property.Parent.Targets.FirstOrDefault() is IDBasedSelectorNode selector )
		{
			void Select( Parameter parameter )
			{
				Property.Parent.NoteStartEdit( Property );
				if ( parameter == null ) selector.ClearParameter();
				else selector.SelectParameter( parameter );
				Property.Parent.NoteChanged( Property );
				Property.Parent.NoteFinishEdit( Property );
			}
			choices.Add( new( "None", "clear", "", () => Select( null ) ) );
			foreach ( var parameter in selector.GetAvailableParameters().OfType<Parameter>() )
				choices.Add( new( parameter.Name, AnimParameterUI.Icon( parameter.Type ), "", () => Select( parameter ) ) );
		}

		Choose( "Find parameter…", choices );
	}
}

[CustomEditor( typeof( int ), NamedEditor = "animgraph.take" )]
internal sealed class AnimationTakeControl : PropertyPicker
{
	private ClipDocument _document;
	private bool _alignment;

	public override void Rebuild()
	{
		_document = Owners.OfType<ClipDocument>().First();
		_alignment = Property.Name == nameof( ClipDocument.AlignmentReferenceTake );
	}

	private IReadOnlyList<string> Takes( bool refresh = false )
		=> _alignment ? _document.GetAlignmentReferenceTakes( refresh ) : _document.GetAnimationTakes( refresh );

	protected override string DisplayValue
	{
		get
		{
			var takes = Takes();
			var index = Property.GetValue<int>();
			return index >= 0 && index < takes.Count ? takes[index] : $"Take {index} (unavailable)";
		}
	}

	protected override void Open() => Choose( "Search takes…", Takes( true )
		.Select( ( name, index ) => new ChoicePopup.Choice( name, "animation", "", () => Commit( index ) ) ) );
}

[CustomEditor( typeof( ulong ), NamedEditor = "animgraph.bodygroups" )]
internal sealed class BodyGroupControl : PropertyPicker
{
	protected override string DisplayValue => "Choose body groups";

	protected override void Open()
	{
		if ( PreviewModel is not { } model ) return;
		var menu = new UI.Menu();
		foreach ( var part in model.Parts.All )
		{
			if ( part.Choices.Count < 2 ) continue;
			var mask = Property.GetValue<ulong>();
			var choices = menu.AddMenu( part.Name, "view_in_ar" );
			foreach ( var choice in part.Choices )
			{
				choices.AddOption( choice.Name, () => Commit( (mask & ~part.Mask) | choice.Mask ) )
					.Checked = (mask & part.Mask) == choice.Mask;
			}
		}
		menu.Open( Button, UI.Popup.PositionMode.BelowLeft );
	}
}

[CustomEditor( typeof( string ), NamedEditor = "animgraph.materials" )]
internal sealed class MaterialGroupControl : PropertyPicker
{
	protected override void Open()
	{
		if ( PreviewModel is not { } model ) return;
		var menu = new UI.Menu();
		menu.AddOption( "Default", () => Commit( "" ) ).Checked = string.IsNullOrEmpty( Property.GetValue<string>() );
		for ( var i = 0; i < model.MaterialGroupCount; i++ )
		{
			var name = model.GetMaterialGroupName( i );
			menu.AddOption( name, () => Commit( name ) ).Checked = name == Property.GetValue<string>();
		}
		menu.Open( Button, UI.Popup.PositionMode.BelowLeft );
	}
}
