using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Editing;

public sealed class ModelDocArchetypeCatalog
{
	private readonly Dictionary<string, ModelDocArchetype> _byId;

	public IReadOnlyList<ModelDocArchetype> Archetypes { get; }

	private ModelDocArchetypeCatalog( IReadOnlyList<ModelDocArchetype> archetypes )
	{
		Archetypes = archetypes;
		_byId = archetypes.ToDictionary( x => x.Id, StringComparer.OrdinalIgnoreCase );
	}

	public static ModelDocArchetypeCatalog Parse( string sourceText )
	{
		ArgumentNullException.ThrowIfNull( sourceText );
		var document = Kv3TextSerializer.Parse( sourceText );
		if ( document.Root is not Kv3ObjectValue root ||
			root.Find( "archetype_list" )?.Value is not Kv3ArrayValue archetypeList )
		{
			throw new FormatException( "Model archetype data must contain an archetype_list array." );
		}

		var archetypes = new List<ModelDocArchetype>();
		foreach ( var value in archetypeList.Values )
		{
			if ( value is not Kv3ObjectValue definition )
				throw new FormatException( "Each model archetype must be an object." );

			var id = GetRequiredString( definition, "id" );
			var baseId = GetString( definition, "base" );
			var baseArchetype = archetypes.FirstOrDefault( x => string.Equals( x.Id, baseId, StringComparison.OrdinalIgnoreCase ) );
			if ( baseId.Length > 0 && baseArchetype is null )
				throw new FormatException( $"Model archetype '{id}' references unknown base '{baseId}'." );

			var checks = baseArchetype?.Checks.ToList() ?? [];
			if ( definition.Find( "check_list" )?.Value is Kv3ArrayValue checkList )
			{
				foreach ( var checkValue in checkList.Values )
				{
					if ( checkValue is not Kv3ObjectValue check )
						throw new FormatException( $"Model archetype '{id}' has a non-object check." );

					checks.Add( new ModelDocArchetypeCheck( GetRequiredString( check, "id" ), check ) );
				}
			}

			archetypes.Add( new ModelDocArchetype( id, checks ) );
		}

		if ( !archetypes.Any( x => string.Equals( x.Id, "default", StringComparison.OrdinalIgnoreCase ) ) )
			archetypes.Add( new ModelDocArchetype( "default", [] ) );

		return new ModelDocArchetypeCatalog( archetypes );
	}

	internal static ModelDocArchetype GetArchetype( ModelDocDocument document, ModelDocArchetypeCatalog catalog )
	{
		if ( catalog is null )
			return null;

		var id = document.RootNode.TryGetMember( "model_archetype", out var value ) &&
			value is Kv3StringValue text ? text.Value : "";
		return catalog.FindOrDefault( id );
	}

	private ModelDocArchetype FindOrDefault( string id )
	{
		if ( !string.IsNullOrWhiteSpace( id ) && _byId.TryGetValue( id, out var archetype ) )
			return archetype;

		return _byId.GetValueOrDefault( "default" );
	}

	internal static string GetString( Kv3ObjectValue value, string name, string fallback = "" ) =>
		value.Find( name )?.Value is Kv3StringValue text ? text.Value : fallback;

	private static string GetRequiredString( Kv3ObjectValue value, string name )
	{
		var result = GetString( value, name );
		if ( result.Length == 0 )
			throw new FormatException( $"Model archetype is missing required string '{name}'." );
		return result;
	}
}

public sealed record ModelDocArchetype( string Id, IReadOnlyList<ModelDocArchetypeCheck> Checks );

public sealed record ModelDocArchetypeCheck( string Id, Kv3ObjectValue Parameters );

public static class ModelDocArchetypeAnalyzer
{
	public static IReadOnlyList<ModelDocDiagnostic> Analyze(
		ModelDocDocument document,
		ModelDocArchetypeCatalog catalog )
	{
		ArgumentNullException.ThrowIfNull( document );
		var archetype = ModelDocArchetypeCatalog.GetArchetype( document, catalog );
		if ( archetype is null )
			return [];

		var diagnostics = new List<ModelDocDiagnostic>();
		foreach ( var check in archetype.Checks )
		{
			switch ( check.Id )
			{
				case "check_prop_data":
					if ( TryGetPropDataMismatch( document, check, out var shouldHave, out var propData ) )
					{
						diagnostics.Add( new ModelDocDiagnostic(
							ModelDocDiagnosticSeverity.Error,
							"ArchetypePropData",
							propData?.Path ?? document.RootNode.Path,
							shouldHave ? "This model archetype requires prop_data." : "This model archetype must not contain prop_data." ) );
					}
					break;
				case "check_has_attachment":
					if ( FindMissingAttachment( document, check ) is { } name )
					{
						diagnostics.Add( new ModelDocDiagnostic(
							ModelDocDiagnosticSeverity.Error,
							"ArchetypeAttachment",
							document.RootNode.Path,
							$"Missing Attachment: {name}" ) );
					}
					break;
				case "check_consistent_eyes":
					CheckEyes( document, diagnostics );
					break;
			}
		}

		return diagnostics;
	}

	internal static string FindMissingAttachment( ModelDocDocument document, ModelDocArchetypeCheck check )
	{
		var name = ModelDocArchetypeCatalog.GetString( check.Parameters, "attachment_name" );
		return name.Length == 0 || document.RootNode.SelfAndDescendants().Any( node =>
			node.ClassName == "Attachment" && node.Name == name ) ? null : name;
	}

	private static void CheckEyes(
		ModelDocDocument document,
		List<ModelDocDiagnostic> diagnostics )
	{
		var nodes = document.RootNode.SelfAndDescendants().ToArray();
		var hasEyeData = nodes.Any( node => node.ClassName == "GenericGameData" &&
			node.TryGetMember( "game_class", out var value ) &&
			value is Kv3StringValue { Value: "eye" or "eye_data_list" } );
		var hasEyesAttachment = nodes.Any( node =>
			node.ClassName == "Attachment" && node.Name == "eyes" );
		if ( hasEyeData && hasEyesAttachment )
			return;

		var message = (hasEyeData, hasEyesAttachment) switch
		{
			(true, false ) => "Should have eyes attachment.",
			(false, true ) => "Should have eye data.",
			_ => "Add eye data and eyes attachment."
		};
		diagnostics.Add( new ModelDocDiagnostic(
			ModelDocDiagnosticSeverity.Error,
			"ArchetypeEyes",
			document.RootNode.Path,
			message ) );
	}

	internal static bool TryGetPropDataMismatch(
		ModelDocDocument document,
		ModelDocArchetypeCheck check,
		out bool shouldHave,
		out ModelDocNode propData )
	{
		shouldHave = check.Parameters.Find( "should_have_prop_data" )?.Value is Kv3BooleanValue { Value: true };
		propData = FindPropData( document );
		return shouldHave != (propData is not null);
	}

	private static ModelDocNode FindPropData( ModelDocDocument document ) =>
		document.RootNode.SelfAndDescendants().FirstOrDefault( node =>
			node.ClassName == "GenericGameData" &&
			node.TryGetMember( "game_class", out var value ) &&
			value is Kv3StringValue { Value: "prop_data" } );
}

public static class ModelDocArchetypeFixes
{
	public static bool FixPropData( ModelDocDocument document, ModelDocArchetypeCatalog catalog )
	{
		ArgumentNullException.ThrowIfNull( document );

		var shouldHave = false;
		ModelDocNode propData = null;
		if ( !GetChecks( document, catalog ).Any( check => check.Id == "check_prop_data" &&
			ModelDocArchetypeAnalyzer.TryGetPropDataMismatch( document, check, out shouldHave, out propData ) ) )
		{
			return false;
		}

		document.ExecuteEdit( shouldHave ? "Add prop_data" : "Remove prop_data", _ =>
		{
			if ( !shouldHave )
			{
				propData.Remove();
				return;
			}

			var gameDataList = ModelDocEditorOperations.GetOrCreateList( document, "GameDataList" );
			var created = document.CreateNode( "GenericGameData", gameDataList );
			created.SetMember( "game_class", new Kv3StringValue( "prop_data" ) );
		} );
		return true;
	}

	public static bool FixAttachment( ModelDocDocument document, ModelDocArchetypeCatalog catalog )
	{
		var name = GetChecks( document, catalog )
			.Where( x => x.Id == "check_has_attachment" )
			.Select( check => ModelDocArchetypeAnalyzer.FindMissingAttachment( document, check ) )
			.FirstOrDefault( x => x is not null );
		if ( name is null )
			return false;

		document.ExecuteEdit( $"Add attachment {name}", _ =>
		{
			var list = ModelDocEditorOperations.GetOrCreateList( document, "AttachmentList" );
			var attachment = document.CreateNode( "Attachment", list );
			attachment.Rename( name );
		} );
		return true;
	}

	public static bool FixEyes( ModelDocDocument document, ModelDocArchetypeCatalog catalog )
	{
		if ( !GetChecks( document, catalog ).Any( x => x.Id == "check_consistent_eyes" ) ||
			!ModelDocArchetypeAnalyzer.Analyze( document, catalog ).Any( x => x.Code == "ArchetypeEyes" ) )
		{
			return false;
		}

		document.ExecuteEdit( "Fix eye data", _ =>
		{
			var nodes = document.RootNode.SelfAndDescendants().ToArray();
			if ( !nodes.Any( node => node.ClassName == "Attachment" && node.Name == "eyes" ) )
			{
				var attachment = document.CreateNode( "Attachment", ModelDocEditorOperations.GetOrCreateList( document, "AttachmentList" ) );
				attachment.Rename( "eyes" );
			}

			if ( !nodes.Any( node => node.ClassName == "GenericGameData" &&
				node.TryGetMember( "game_class", out var value ) &&
				value is Kv3StringValue { Value: "eye" or "eye_data_list" } ) )
			{
				var list = ModelDocEditorOperations.GetOrCreateList( document, "GameDataList" );
				AddEyeData( document, list, "right_eye" );
				AddEyeData( document, list, "left_eye" );
			}
		} );
		return true;
	}

	private static IReadOnlyList<ModelDocArchetypeCheck> GetChecks( ModelDocDocument document, ModelDocArchetypeCatalog catalog ) =>
		ModelDocArchetypeCatalog.GetArchetype( document, catalog )?.Checks ?? [];

	private static void AddEyeData( ModelDocDocument document, ModelDocNode list, string name )
	{
		var eye = document.CreateNode( "GenericGameData", list );
		eye.Rename( name );
		eye.SetMember( "game_class", new Kv3StringValue( "eye" ) );
	}
}
