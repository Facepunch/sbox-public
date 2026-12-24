using static Editor.Inspectors.AssetInspector;

namespace Editor.Inspectors;

/// <summary>
/// A material asset in the inspector: its sheet (<see cref="MaterialSheetWidget"/>), edited live everywhere the material
/// draws. The inspector's Save writes it; closing with unsaved edits asks first.
/// </summary>
[CanEdit( "asset:vmat" )]
public class MaterialAssetInspector : Widget, IAssetInspector
{
	MaterialSheetWidget _sheet;

	[EditorForAssetType( "vmat" )]
	public static void OpenMaterial( Asset asset ) => EditorUtility.InspectorObject = asset;

	public MaterialAssetInspector( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
	}

	public void SetAsset( Asset asset )
	{
		Layout.Clear( true );
		// The inspector's Save saves it
		_sheet = Layout.Add( new MaterialSheetWidget( this, asset ) { ShowsSave = false, ShowsBar = false, ShowsPacks = true } );
	}

	public void SetInspector( AssetInspector inspector )
	{
		// The sheet wants the height: the preview under it is the generic asset one
		inspector.SetPreviewHeight( 200 );

		if ( _sheet?.Session is not { } session ) return;

		// The sheet's bar is the inspector's toolbar here
		var undo = inspector.AddToolbarOption( new Option( "Undo", "undo", session.Undo ) );
		undo.Bind( "Enabled" ).ReadOnly().From( () => session.CanUndo, null );
		var redo = inspector.AddToolbarOption( new Option( "Redo", "redo", session.Redo ) );
		redo.Bind( "Enabled" ).ReadOnly().From( () => session.CanRedo, null );
		var revert = inspector.AddToolbarOption( new Option( "Revert to Saved", "restore", session.Revert ) );
		revert.Bind( "Enabled" ).ReadOnly().From( () => session.IsDirty || session.HasExternalChanges, null );
		inspector.AddToolbarOption( new Option( "Save As", "save_as", session.SaveAs ) );
		inspector.AddToolbarOption( new Option( "Force Compile", "refresh", session.ForceCompile ) );

		inspector.BindSaveToUnsavedChanges();
		inspector.OnSave += session.Save;
		inspector.OnReset += session.Discard;
	}
}
