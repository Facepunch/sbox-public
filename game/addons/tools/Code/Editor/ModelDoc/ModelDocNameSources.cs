using Sandbox.ModelDoc.Document;

namespace Editor.ModelDoc;

internal sealed class ModelDocNameSources
{
	private Model _model;
	private ModelDocDocument _document;
	private readonly Dictionary<string, string[]> _streamCache = new( StringComparer.OrdinalIgnoreCase );

	public void SetModel( Model model )
	{
		_model = model is null || model.IsError ? null : model;

		_streamCache.Clear();
	}

	// Nothing else knows which streams a source mesh holds, so the files have to be read
	public string[] SourceMeshStreams( ModelDocDocument document )
	{
		if ( _document != document )
		{
			_document = document;
			_streamCache.Clear();
		}

		if ( document?.RootNode is not { } root )
			return [];

		var names = new List<string>();

		foreach ( var path in root.SelfAndDescendants().Select( x => ModelDocKv3Read.String( x, "filename" ) ).Where( x => x.Length > 0 ) )
		{
			if ( !_streamCache.TryGetValue( path, out var streams ) )
			{
				streams = [.. EditorUtility.GetSourceMeshStreams( path )];
				_streamCache[path] = streams;
			}

			foreach ( var stream in streams )
			{
				if ( !names.Contains( stream, StringComparer.OrdinalIgnoreCase ) )
					names.Add( stream );
			}
		}

		return [.. names];
	}

	public IEnumerable<string> ForSubtype( string subtype )
	{
		if ( subtype == "MODELDOC_ATTRIBUTE_SUBTYPE_SURFACE_PROPERTY_NAME" )
			return Surfaces();

		if ( _model is null )
			return [];

		return subtype switch
		{
			"MODELDOC_ATTRIBUTE_SUBTYPE_BONE_NAME" => _model.Bones.AllBones.Select( x => x.Name ),
			"MODELDOC_ATTRIBUTE_SUBTYPE_ATTACHMENT_NAME" => _model.Attachments.All.Select( x => x.Name ),
			"MODELDOC_ATTRIBUTE_SUBTYPE_MORPH_SHAPE_NAME" or "MODELDOC_ATTRIBUTE_SUBTYPE_MORPH_CHANNEL_NAME" => _model.Morphs.Names ?? [],
			"MODELDOC_ATTRIBUTE_SUBTYPE_PHYSICS_BODY_NAME" or "MODELDOC_ATTRIBUTE_SUBTYPE_PHYSICS_JOINT_PARENT" =>
				_model.Physics?.Parts.Select( x => x.BoneName ).Where( x => !string.IsNullOrEmpty( x ) ) ?? [],
			"MODELDOC_ATTRIBUTE_SUBTYPE_MATERIAL_GROUP_NAME" => MaterialGroups(),
			_ => []
		};
	}

	private IEnumerable<string> MaterialGroups()
	{
		for ( var index = 0; index < _model.MaterialGroupCount; index++ )
			yield return _model.GetMaterialGroupName( index );
	}

	private static IEnumerable<string> Surfaces() =>
		ResourceLibrary.GetAll<Surface>().Select( x => x.ResourceName );
}
