using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.ModelDoc.Document;

// Edits the parsed KV3 directly, so member order, unknown classes and custom-transfer payloads survive a round trip.
public sealed class ModelDocDocument
{
	private const string RootNodeMemberName = "rootNode";
	private const string ExtraDataMemberName = "extra_data";
	private const string RootNodePath = "$.rootNode";
	private const string DetachedPath = "$.<detached>";
	// Attributes removed from the current native tables but retained in shipped modeldoc30 content.
	private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> s_compatibilityKeys =
		new Dictionary<string, IReadOnlySet<string>>( StringComparer.Ordinal )
		{
			["BodyGroupChoice"] = new HashSet<string>( StringComparer.Ordinal ) { "meshes" },
			["BreakPieceEmbedded"] = new HashSet<string>( StringComparer.Ordinal )
			{
				"collision_group", "fade_max_dist", "fade_min_dist", "is_ragdoll", "name_mode"
			},
			["LODGroupAll"] = new HashSet<string>( StringComparer.Ordinal ) { "meshes" },
			["MaterialGroup"] = new HashSet<string>( StringComparer.Ordinal ) { "remaps", "global_default_material", "use_global_default" },
			["PhysicsHullFile"] = new HashSet<string>( StringComparer.Ordinal ) { "collision_prop", "import_filter" },
			["PhysicsHullFromRender"] = new HashSet<string>( StringComparer.Ordinal )
			{
				"collision_group", "collision_interact_as", "collision_interact_exclude", "collision_interact_with", "collision_prop"
			},
			["PhysicsMeshFile"] = new HashSet<string>( StringComparer.Ordinal ) { "import_filter" },
			["PhysicsShapeBox"] = new HashSet<string>( StringComparer.Ordinal ) { "collision_prop" },
			["RenderMeshMarkup"] = new HashSet<string>( StringComparer.Ordinal ) { "cpu_access" }
		};

	private readonly List<ModelDocDiagnostic> _diagnostics = [];
	private readonly List<HistoryEntry> _undoHistory = [];
	private readonly List<HistoryEntry> _redoHistory = [];
	private Kv3Document _kv3;
	private Kv3Document _savedBaseline;
	private bool _hasPendingUpgrade;
	private string _savedSourceText;
	private ModelDocEditTransaction _activeTransaction;
	private Kv3Document _activeBefore;
	private ModelDocNode _rootNode;

	private ModelDocDocument( Kv3Document kv3, bool hasPendingUpgrade, string sourcePath )
	{
		_kv3 = kv3;
		SourcePath = sourcePath;
		_rootNode = new ModelDocNode( this, RequireRootNode( Envelope ) );
		_savedBaseline = CloneDocument( kv3 );
		_hasPendingUpgrade = hasPendingUpgrade;
		Validate();
	}

	public ModelDocSchema Schema => ModelDocSchemaData.Instance;
	public string SourcePath { get; private set; }
	public Kv3Document Kv3 => _kv3;
	private Kv3ObjectValue Envelope => _kv3.Root as Kv3ObjectValue
		?? throw new InvalidOperationException( "A ModelDoc document envelope must be an object." );
	public ModelDocNode RootNode => _rootNode;
	public IReadOnlyList<ModelDocDiagnostic> Diagnostics => _diagnostics;
	// Ignores the format upgrade performed on load.
	public bool HasUnsavedEdits => !_kv3.SemanticEquals( _savedBaseline );
	public bool IsDirty => _hasPendingUpgrade || HasUnsavedEdits;
	public bool CanUndo => _undoHistory.Count > 0;
	public bool CanRedo => _redoHistory.Count > 0;
	public string UndoDescription => CanUndo ? _undoHistory[^1].Description : "";
	public string RedoDescription => CanRedo ? _redoHistory[^1].Description : "";

	public static ModelDocDocument CreateEmpty()
	{
		var encoding = Kv3Header.Generic;
		var format = ModelDocFormats.Current;
		var header = new Kv3Header( encoding.EncodingName, encoding.EncodingVersion, format.Name, format.Guid.ToString( "D" ) );
		var rootNode = new Kv3ObjectValue( [new Kv3Member( "_class", new Kv3StringValue( "RootNode" ) )] );
		return new ModelDocDocument( new Kv3Document( header, new Kv3ObjectValue( [new Kv3Member( RootNodeMemberName, rootNode )] ) ), false, "" );
	}

	// Upgrades to modeldoc30 before exposing the document.
	public static ModelDocDocument Parse( string sourceText, string sourcePath = "" )
	{
		ArgumentNullException.ThrowIfNull( sourceText );

		Kv3Document kv3;
		try
		{
			kv3 = Kv3TextSerializer.Parse( sourceText );
		}
		catch ( Kv3ParseException exception )
		{
			throw new ModelDocDocumentException(
				$"Could not parse ModelDoc text: {exception.Message}",
				[new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, "ParseFailed", "$", exception.Message )] );
		}

		var sourceFormatVersion = kv3.Header.FormatVersion;

		try
		{
			ModelDocFormats.ResolveFromHeader( kv3.Header );
			ModelDocUpgrader.UpgradeToCurrent( kv3 );
		}
		catch ( ModelDocUpgradeException exception )
		{
			var code = kv3.Header.FormatName.StartsWith( "modeldoc", StringComparison.Ordinal )
				? "UpgradeFailed"
				: "UnsupportedFormat";
			throw new ModelDocDocumentException(
				$"Could not upgrade ModelDoc text: {exception.Message}",
				[new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, code, "$", exception.Message )] );
		}

		try
		{
			return new ModelDocDocument( kv3, sourceFormatVersion != kv3.Header.FormatVersion, sourcePath ?? "" );
		}
		catch ( InvalidOperationException exception ) when ( exception is not ModelDocDocumentException )
		{
			throw new ModelDocDocumentException(
				$"Malformed ModelDoc document: {exception.Message}",
				[new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, "EnvelopeInvalid", "$", exception.Message )] );
		}
	}

	public static ModelDocDocument Load( string path )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		var fullPath = Path.GetFullPath( path );
		var sourceText = File.ReadAllText( fullPath );
		var document = Parse( sourceText, fullPath );
		document._savedSourceText = sourceText;
		return document;
	}

	public IReadOnlyList<ModelDocDiagnostic> Validate()
	{
		_diagnostics.Clear();
		ValidateEnvelope();
		ValidateNode( RootNode, parent: null, RootNodePath );
		return Diagnostics;
	}

	public string Serialize() => Kv3TextSerializer.Write( _kv3 );

	public bool SourceMatchesDisk() =>
		_savedSourceText is not null && File.Exists( SourcePath ) && File.ReadAllText( SourcePath ) == _savedSourceText;

	public void EnsureSourceUnchanged()
	{
		if ( _savedSourceText is not null && !SourceMatchesDisk() )
			throw new IOException( $"'{SourcePath}' changed on disk since it was opened or saved." );
	}

	public void Save()
	{
		if ( SourcePath.Length == 0 )
			throw new InvalidOperationException( "This document was parsed from text and has no source path. Use Save(path)." );

		Save( SourcePath );
	}

	// Writes to a temporary file in the destination directory, then replaces the target.
	public void Save( string path ) => WriteSource( path, export: false );

	/// <summary>Write a separate copy without changing the open source or its saved baseline.</summary>
	public void Export( string path ) => WriteSource( path, export: true );

	private void WriteSource( string path, bool export )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		if ( _activeTransaction is not null )
			throw new InvalidOperationException( "Cannot save during an active ModelDoc edit transaction." );

		var fullPath = Path.GetFullPath( path );
		var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var sameSource = string.Equals( fullPath, SourcePath, pathComparison );
		if ( export && sameSource )
			throw new InvalidOperationException( "Use Save to update the open source file." );

		var directory = Path.GetDirectoryName( fullPath );
		if ( string.IsNullOrEmpty( directory ) || !Directory.Exists( directory ) )
			throw new DirectoryNotFoundException( $"The ModelDoc save directory '{directory}' does not exist." );

		var temporaryPath = Path.Combine( directory, $".{Path.GetFileName( fullPath )}.{Guid.NewGuid():N}.tmp" );
		var text = Serialize();

		try
		{
			File.WriteAllText( temporaryPath, text, new UTF8Encoding( encoderShouldEmitUTF8Identifier: false ) );

			if ( sameSource )
				EnsureSourceUnchanged();

			if ( File.Exists( fullPath ) )
				File.Replace( temporaryPath, fullPath, destinationBackupFileName: null );
			else
				File.Move( temporaryPath, fullPath );
		}
		finally
		{
			if ( File.Exists( temporaryPath ) )
				File.Delete( temporaryPath );
		}

		if ( export )
			return;

		SourcePath = fullPath;
		_savedSourceText = text;
		AcceptSavedBaseline();
	}

	internal void AcceptSavedBaseline()
	{
		_savedBaseline = CloneDocument( _kv3 );
		_hasPendingUpgrade = false;
	}

	public void ResetToSavedBaseline()
	{
		if ( _activeTransaction is not null )
			throw new InvalidOperationException( "Cannot reset a ModelDoc document during an active edit transaction." );

		Restore( _savedBaseline );
		_undoHistory.Clear();
		_redoHistory.Clear();
	}

	public ModelDocEditTransaction BeginEdit( string description )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( description );
		if ( _activeTransaction is not null )
			throw new InvalidOperationException( "Nested ModelDoc edit transactions are not supported." );

		_activeBefore = CloneDocument( _kv3 );
		_activeTransaction = new ModelDocEditTransaction( this, description );
		return _activeTransaction;
	}

	public void ExecuteEdit( string description, Action<ModelDocDocument> edit )
	{
		ArgumentNullException.ThrowIfNull( edit );
		using var transaction = BeginEdit( description );
		edit( this );
		transaction.Commit();
	}

	public void Undo()
	{
		if ( _activeTransaction is not null )
			throw new InvalidOperationException( "Cannot undo during an active ModelDoc edit transaction." );
		if ( _undoHistory.Count == 0 )
			throw new InvalidOperationException( "There is no ModelDoc edit to undo." );

		var entry = _undoHistory[^1];
		_undoHistory.RemoveAt( _undoHistory.Count - 1 );
		Restore( entry.Before );
		_redoHistory.Add( entry );
	}

	public void Redo()
	{
		if ( _activeTransaction is not null )
			throw new InvalidOperationException( "Cannot redo during an active ModelDoc edit transaction." );
		if ( _redoHistory.Count == 0 )
			throw new InvalidOperationException( "There is no ModelDoc edit to redo." );

		var entry = _redoHistory[^1];
		_redoHistory.RemoveAt( _redoHistory.Count - 1 );
		Restore( entry.After );
		_undoHistory.Add( entry );
	}

	public ModelDocNode CreateNode( string serializedClass, ModelDocNode parent )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( serializedClass );
		ArgumentNullException.ThrowIfNull( parent );
		RequireOwnedNode( parent );

		if ( !Schema.TryGetBySerializedName( serializedClass, out var nodeSchema ) )
			throw new ModelDocEditException( parent.Path, $"Cannot create unknown ModelDoc class '{serializedClass}'." );

		if ( nodeSchema.SerializedName == "RootNode" )
			throw new ModelDocEditException( parent.Path, "The RootNode is the document envelope root and cannot be created as a child." );

		ValidatePlacement( nodeSchema, parent, parent.Path, "created" );
		return CreateNodeValue( nodeSchema, parent );
	}

	// Folder is the editor-only organizational node used to group arbitrary siblings.
	public ModelDocNode CreateFolder( string name, ModelDocNode parent )
	{
		ArgumentNullException.ThrowIfNull( name );
		ArgumentNullException.ThrowIfNull( parent );
		RequireOwnedNode( parent );

		if ( !Schema.TryGetBySerializedName( "Folder", out var nodeSchema ) )
			throw new ModelDocEditException( parent.Path, "The ModelDoc schema does not define Folder." );
		if ( !IsParentAllowed( parent, nodeSchema ) )
			throw new ModelDocEditException( parent.Path, $"Folder is not valid under '{parent.ClassName}'." );

		var folder = CreateNodeValue( nodeSchema, parent );
		folder.SetMember( "name", new Kv3StringValue( name ) );
		if ( !folder.TryGetMember( "children", out _ ) )
			folder.SetMember( "children", new Kv3ArrayValue() );
		return folder;
	}

	/// <summary>Creates a node of any class, including those the editor doesn't let you add yourself.</summary>
	internal ModelDocNode CreateNodeValue( ModelDocNodeSchema nodeSchema, ModelDocNode parent )
	{
		var value = new Kv3ObjectValue();
		value.Members.Add( new Kv3Member( "_class", new Kv3StringValue( nodeSchema.SerializedName ) ) );

		foreach ( var attribute in GetEffectiveAttributes( nodeSchema ) )
		{
			if ( value.Find( attribute.SerializedName ) is not null ||
				(attribute.Flags & (ModelDocAttributeFlags.NoAutoSerialize | ModelDocAttributeFlags.OmitDefault)) != 0 ||
				!ModelDocValue.TryCreateDefault( attribute, out var defaultValue ) )
			{
				continue;
			}

			value.Members.Add( new Kv3Member( attribute.SerializedName, defaultValue ) );
		}

		var child = new ModelDocNode( this, value );
		parent.AddChildInternal( child, index: -1 );
		Validate();
		return child;
	}

	internal void CompleteTransaction( ModelDocEditTransaction transaction, bool commit )
	{
		if ( !ReferenceEquals( transaction, _activeTransaction ) )
			throw new InvalidOperationException( "This ModelDoc edit transaction is not active." );

		var before = _activeBefore;
		_activeBefore = null;
		_activeTransaction = null;

		if ( !commit )
		{
			Restore( before );
			return;
		}

		if ( !_kv3.SemanticEquals( before ) )
		{
			_undoHistory.Add( new HistoryEntry( transaction.Description, before, CloneDocument( _kv3 ) ) );
			_redoHistory.Clear();
			Validate();
		}
	}

	internal ModelDocNode GetParent( ModelDocNode child ) => FindParent( RootNode, child.Value );

	internal string GetNodePath( Kv3ObjectValue target )
	{
		if ( ReferenceEquals( target, RootNode.Value ) )
			return RootNodePath;

		return FindNodePath( RootNode, target, RootNodePath ) ?? DetachedPath;
	}

	internal bool IsParentAllowed( ModelDocNode parent, ModelDocNodeSchema childSchema )
	{
		while ( parent?.Schema?.ClassName == "CModelDocFolder" )
			parent = parent.Parent;

		if ( parent is null )
			return false;

		if ( parent.Schema?.AllowsChildrenOfAnyType == true )
			return true;

		var allowedParents = GetAllowedParents( childSchema );
		if ( allowedParents.Count == 0 )
			return false;

		if ( !parent.IsKnownClass )
			return allowedParents.Any( value => string.Equals( value, parent.ClassName, StringComparison.Ordinal ) );

		var parentBaseChain = Schema.GetBaseChain( parent.Schema.ClassName ).ToArray();
		foreach ( var allowedParent in allowedParents )
		{
			if ( parentBaseChain.Any( candidate =>
				string.Equals( candidate.SerializedName, allowedParent, StringComparison.Ordinal ) ) )
			{
				return true;
			}
		}

		return false;
	}

	internal void ValidateExistingPlacement( ModelDocNode node, ModelDocNode parent )
	{
		if ( node.Schema is null )
			throw new ModelDocEditException( node.Path, $"Unknown class '{node.ClassName}' cannot be safely placed in the document tree." );

		if ( !IsParentAllowed( parent, node.Schema ) )
		{
			throw new ModelDocEditException( node.Path,
				$"Class '{node.ClassName}' is not valid under '{parent.ClassName}'." );
		}
	}

	internal void ValidateClassAssignment( ModelDocNode node, ModelDocNodeSchema nodeSchema )
	{
		var parent = GetParent( node )
			?? throw new ModelDocEditException( node.Path, "The node is detached from its parent." );

		ValidatePlacement( nodeSchema, parent, node.Path, "assigned" );

		foreach ( var member in node.Value.Members )
		{
			if ( member.Name is "_class" or "children" ||
				!ModelDocNode.TryGetAttribute( Schema, nodeSchema, member.Name, out var attribute ) ||
				ModelDocValue.IsValueCompatible( attribute, member.Value, out var expected ) )
			{
				continue;
			}

			throw new ModelDocEditException( node.Path,
				$"Existing member '{member.Name}' is incompatible with class '{nodeSchema.SerializedName}'; expected {expected}." );
		}
	}

	internal void RequireOwnedNode( ModelDocNode node )
	{
		if ( !ReferenceEquals( node.Document, this ) || !RootNode.SelfAndDescendants().Any( x => ReferenceEquals( x.Value, node.Value ) ) )
			throw new ModelDocEditException( node.Path, "The node is detached from this document." );
	}

	private void Restore( Kv3Document snapshot )
	{
		_kv3 = CloneDocument( snapshot );
		_rootNode = new ModelDocNode( this, RequireRootNode( Envelope ) );
		Validate();
	}

	private static Kv3Document CloneDocument( Kv3Document document )
	{
		var header = document.Header;
		return new Kv3Document(
			new Kv3Header( header.EncodingName, header.EncodingVersion, header.FormatName, header.FormatVersion ),
			document.Root.Clone() );
	}

	private void ValidateEnvelope()
	{
		var rootMemberCount = 0;
		for ( var i = 0; i < Envelope.Members.Count; i++ )
		{
			var member = Envelope.Members[i];
			var path = $"$.{member.Name}";
			if ( string.Equals( member.Name, RootNodeMemberName, StringComparison.Ordinal ) )
			{
				rootMemberCount++;
				if ( member.Value is not Kv3ObjectValue )
					AddDiagnostic( ModelDocDiagnosticSeverity.Error, "EnvelopeRootType", path, "The canonical rootNode member must be an object." );
			}
			else if ( string.Equals( member.Name, ExtraDataMemberName, StringComparison.Ordinal ) )
			{
				continue;
			}
			else
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Warning, "PreservedEnvelopeData", path,
					"Unknown envelope data is preserved without interpretation." );
			}
		}

		if ( rootMemberCount != 1 )
			AddDiagnostic( ModelDocDiagnosticSeverity.Error, "EnvelopeRootCount", "$", "The canonical envelope must contain exactly one rootNode member." );
	}

	private void ValidateNode( ModelDocNode node, ModelDocNode parent, string path )
	{
		if ( node.Value.Find( "_class" )?.Value is not Kv3StringValue )
		{
			AddDiagnostic( ModelDocDiagnosticSeverity.Error, "NodeClassMissing", path,
				"ModelDoc nodes must have a string _class member." );
			return;
		}

		if ( ModelDocSchema.LegacyAnimationLists.Contains( node.ClassName ) )
		{
			AddDiagnostic( ModelDocDiagnosticSeverity.Info, "LegacyAnimation", path,
				"Legacy animation still compiles but can't be edited. Convert it to clips to edit it in the animation graph editor." );
			return;
		}

		var schema = node.Schema;
		if ( schema is null )
		{
			AddDiagnostic( ModelDocDiagnosticSeverity.Warning, "PreservedUnknownClass", path,
				$"Unknown ModelDoc class '{node.ClassName}' is preserved without interpretation." );
		}
		else
		{
			if ( ReferenceEquals( node.Value, RootNode.Value ) && !string.Equals( node.ClassName, "RootNode", StringComparison.Ordinal ) )
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Error, "RootClassInvalid", path,
					$"The rootNode must use _class \"RootNode\", not \"{node.ClassName}\"." );
			}

			if ( parent is not null && !IsParentAllowed( parent, schema ) )
			{
				// The native loader preserves existing children even when its editor forbids placing them here.
				AddDiagnostic( ModelDocDiagnosticSeverity.Warning, "ParentClassInvalid", path,
					$"Class '{node.ClassName}' cannot be a child of '{parent.ClassName}'." );
			}
		}

		if ( !ModelDocNode.IsValidName( node.Name ) )
		{
			AddDiagnostic( ModelDocDiagnosticSeverity.Warning, "NameInvalid", path,
				$"The compiler leaves out '{node.Name}'. A name can only have letters, numbers and underscores." );
		}

		foreach ( var member in node.Value.Members )
		{
			var memberPath = $"{path}.{member.Name}";
			if ( member.Name == "_class" )
				continue;

			if ( member.Name == "children" )
			{
				if ( member.Value is not Kv3ArrayValue children )
				{
					AddDiagnostic( ModelDocDiagnosticSeverity.Error, "ChildrenTypeInvalid", memberPath, "The children member must be an array." );
					continue;
				}

				// Node paths only resolve through the first children member.
				var reachable = path != DetachedPath && ReferenceEquals( children, node.GetChildrenValue() );
				for ( var i = 0; i < children.Values.Count; i++ )
				{
					if ( children.Values[i] is not Kv3ObjectValue childValue )
					{
						AddDiagnostic( ModelDocDiagnosticSeverity.Error, "ChildNodeTypeInvalid", $"{memberPath}[{i}]", "A child node must be an object." );
						continue;
					}

					ValidateNode( new ModelDocNode( this, childValue ), node, reachable ? $"{memberPath}[{i}]" : DetachedPath );
				}

				continue;
			}

			if ( ModelDocNode.TryGetAttribute( Schema, schema, member.Name, out var attribute ) )
			{
				if ( !ModelDocValue.IsValueCompatible( attribute, member.Value, out var expected ) )
				{
					AddDiagnostic( ModelDocDiagnosticSeverity.Error, "AttributeValueTypeInvalid", memberPath,
						$"Attribute '{member.Name}' on class '{node.ClassName}' must be {expected}, not {member.Value.Kind}." );
				}

				continue;
			}

			if ( ModelDocValue.IsDynamicKey( member.Name ) )
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Info, "PreservedDynamicData", memberPath,
					"Permitted dynamic node data is preserved without interpretation." );
			}
			else if ( schema?.HasCustomTransfer == true )
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Info, "PreservedCustomTransferData", memberPath,
					$"Custom-transfer data on class '{node.ClassName}' is preserved without interpretation." );
			}
			else if ( IsGameData( schema ) )
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Info, "PreservedGameData", memberPath,
					"Game-data payload is preserved without interpretation." );
			}
			else if ( IsCompatibilityKey( node.ClassName, member.Name ) )
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Info, "PreservedCompatibilityData", memberPath,
					$"Shipped compatibility key '{member.Name}' on class '{node.ClassName}' is preserved without interpretation." );
			}
			else
			{
				AddDiagnostic( ModelDocDiagnosticSeverity.Warning, "PreservedUnknownKey", memberPath,
					$"Unknown key '{member.Name}' on class '{node.ClassName}' is preserved without interpretation." );
			}
		}
	}

	private IEnumerable<ModelDocAttributeSchema> GetEffectiveAttributes( ModelDocNodeSchema schema )
	{
		return Schema.GetInheritedAttributes( schema.ClassName )
			.GroupBy( x => x.SerializedName, StringComparer.Ordinal ).Select( x => x.Last() );
	}

	private IReadOnlyList<string> GetAllowedParents( ModelDocNodeSchema nodeSchema )
	{
		return Schema.GetBaseChain( nodeSchema.ClassName )
			.SelectMany( candidate => candidate.ValidParents ?? Array.Empty<string>() )
			.Distinct( StringComparer.Ordinal )
			.ToArray();
	}

	private bool IsGameData( ModelDocNodeSchema schema )
	{
		if ( schema is null )
			return false;

		return Schema.GetBaseChain( schema.ClassName )
			.Any( candidate => string.Equals( candidate.ClassName, "CModelDocGameData", StringComparison.Ordinal ) );
	}

	private static bool IsCompatibilityKey( string className, string key )
	{
		return s_compatibilityKeys.TryGetValue( className, out var keys ) && keys.Contains( key );
	}

	private void ValidatePlacement( ModelDocNodeSchema nodeSchema, ModelDocNode parent, string path, string verb )
	{
		if ( nodeSchema.IsAbstract )
			throw new ModelDocEditException( path, $"Class '{nodeSchema.SerializedName}' is abstract and cannot be {verb}." );

		if ( nodeSchema.NotCreatedInEditor )
			throw new ModelDocEditException( path, $"Class '{nodeSchema.SerializedName}' is marked NotCreatedInEditor and cannot be {verb}." );

		if ( !IsParentAllowed( parent, nodeSchema ) )
			throw new ModelDocEditException( path, $"Class '{nodeSchema.SerializedName}' is not valid under '{parent.ClassName}'." );

		if ( nodeSchema.CreationBehavior == ModelDocNodeCreationBehavior.OmnipresentSingleton &&
			RootNode.SelfAndDescendants().Any( x => x.ClassName == nodeSchema.SerializedName ) )
		{
			throw new ModelDocEditException( path, $"Singleton class '{nodeSchema.SerializedName}' already exists in this document." );
		}
	}

	private static Kv3ObjectValue RequireRootNode( Kv3ObjectValue envelope )
	{
		if ( envelope.Find( RootNodeMemberName )?.Value is not Kv3ObjectValue rootNode )
			throw new InvalidOperationException( "The canonical ModelDoc envelope must contain an object rootNode member." );

		return rootNode;
	}

	private ModelDocNode FindParent( ModelDocNode current, Kv3ObjectValue target )
	{
		foreach ( var child in current.Children )
		{
			if ( ReferenceEquals( child.Value, target ) )
				return current;

			var parent = FindParent( child, target );
			if ( parent is not null )
				return parent;
		}

		return null;
	}

	private static string FindNodePath( ModelDocNode current, Kv3ObjectValue target, string path )
	{
		var children = current.GetChildrenValue();
		if ( children is null )
			return null;

		for ( var i = 0; i < children.Values.Count; i++ )
		{
			if ( children.Values[i] is not Kv3ObjectValue child )
				continue;

			var childPath = $"{path}.children[{i}]";
			if ( ReferenceEquals( child, target ) )
				return childPath;

			var nestedPath = FindNodePath( new ModelDocNode( current.Document, child ), target, childPath );
			if ( nestedPath is not null )
				return nestedPath;
		}

		return null;
	}

	private void AddDiagnostic( ModelDocDiagnosticSeverity severity, string code, string path, string message )
	{
		_diagnostics.Add( new ModelDocDiagnostic( severity, code, path, message ) );
	}

	private sealed record HistoryEntry( string Description, Kv3Document Before, Kv3Document After );
}
