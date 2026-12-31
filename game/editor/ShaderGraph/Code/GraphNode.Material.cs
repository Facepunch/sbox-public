using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// These values describe the published material editor. They do not affect shading.
	private readonly record struct MaterialDetails( string Group, int GroupOrder, int Priority, string Suffix );
	private MaterialEdit Details => (fieldEdits?.GetValueOrDefault( "UI" ) as OptionBlock)?.Material;
	internal string ParameterGroup => Details?.Value.Group ?? ReadName( MaterialSettings?["PrimaryGroup"] as JsonObject ) ?? "";
	internal int GroupOrder => Details?.Value.GroupOrder ?? Priority( MaterialSettings?["PrimaryGroup"] as JsonObject );
	internal int ParameterOrder => Details?.Value.Priority ?? Priority( MaterialSettings );
	private string CustomSuffix => Details?.Value.Suffix ?? GraphDocument.NormalizeSuffix( MaterialSettings?["CustomExtension"]?.ToString() );

	internal void SetMaterialDetails( GraphDocument document, string group = null, int? priority = null, string suffix = null, int? groupOrder = null )
	{
		var current = Details?.Value ?? new MaterialDetails( ParameterGroup, GroupOrder, ParameterOrder, CustomSuffix );
		var next = current with
		{
			Group = group ?? current.Group,
			GroupOrder = groupOrder ?? current.GroupOrder,
			Priority = priority ?? current.Priority,
			Suffix = suffix ?? current.Suffix
		};
		if ( current == next ) return;

		var edit = EditBlock( "UI" ).Material ??= new( current, MaterialSettingsError != null );
		// A Blackboard reorder changes material presentation only. Keep the existing preview and node panels.
		document.History.SetSetting( document, this, edit, next, previewPort: suffix == null ? "MaterialGroup" : "FileSuffix" );
	}

	// A single history endpoint covers group, sort order and suffix. Never replace
	// a whole imported group just to change its name or discard its sort settings.
	private sealed class MaterialEdit : ISetting<MaterialDetails>
	{
		private readonly MaterialDetails original;
		private readonly bool checkWarning;

		public MaterialEdit( MaterialDetails initial, bool checkWarning )
		{
			Value = original = initial;
			this.checkWarning = checkWarning;
		}

		public MaterialDetails Value { get; set; }
		public bool Changed => Value != original;
		public bool GroupChanged => Value.Group != original.Group;
		public bool GroupOrderChanged => Value.GroupOrder != original.GroupOrder;
		public bool PriorityChanged => Value.Priority != original.Priority;
		private bool SuffixChanged => Value.Suffix != original.Suffix;

		public void Apply( GraphDocument document, GraphNode node, MaterialDetails value )
		{
			var warning = checkWarning ? node.MaterialSettingsError : null;
			Value = value;
			node.InvalidateMaterialDetails();

			// Editing a damaged imported field can clear or restore its diagnostic.
			if ( checkWarning && warning != node.MaterialSettingsError )
			{
				if ( document.History.PendingEdit is { Port: "MaterialGroup" } edit ) edit.Port = "UI";
				document.NotifyShaderNodeChanged( node );
			}
			else document.MaterialChanged( node );
		}

		public bool Replaced( string key ) => key switch
		{
			"PrimaryGroup" => GroupChanged || GroupOrderChanged,
			"Priority" => PriorityChanged,
			"CustomExtension" => SuffixChanged,
			_ => false
		};

		public void Encode( JsonObject ui )
		{
			if ( GroupChanged || GroupOrderChanged )
			{
				var primary = ui["PrimaryGroup"] as JsonObject ?? new();
				if ( GroupChanged )
				{
					if ( Value.Group.Length == 0 ) primary.Remove( "Name" );
					else primary["Name"] = Value.Group;
				}
				if ( GroupOrderChanged ) primary["Priority"] = Value.GroupOrder;
				if ( primary.Count == 0 ) ui.Remove( "PrimaryGroup" );
				else if ( primary.Parent == null ) ui["PrimaryGroup"] = primary;
			}
			if ( PriorityChanged )
			{
				if ( Value.Priority == 0 ) ui.Remove( "Priority" );
				else ui["Priority"] = Value.Priority;
			}
			if ( SuffixChanged )
			{
				if ( Value.Suffix.Length == 0 ) ui.Remove( "CustomExtension" );
				else ui["CustomExtension"] = "_" + Value.Suffix;
			}
		}

		public void Write( Utf8JsonWriter writer, JsonObject ui )
		{
			if ( PriorityChanged && Value.Priority != 0 ) writer.WriteNumber( "Priority", Value.Priority );
			if ( SuffixChanged && Value.Suffix.Length > 0 ) writer.WriteString( "CustomExtension", "_" + Value.Suffix );
			if ( !GroupChanged && !GroupOrderChanged ) return;

			var primary = ui?["PrimaryGroup"] as JsonObject;
			if ( !GroupOrderChanged && Value.Group.Length == 0 && (primary == null || primary.Count == 1 && primary.ContainsKey( "Name" )) ) return;
			writer.WriteStartObject( "PrimaryGroup" );
			if ( GroupChanged && Value.Group.Length > 0 ) writer.WriteString( "Name", Value.Group );
			if ( GroupOrderChanged ) writer.WriteNumber( "Priority", Value.GroupOrder );
			for ( int i = 0; i < (primary?.Count ?? 0); i++ )
			{
				var (key, value) = primary.GetAt( i );
				if ( (key == "Name" && GroupChanged) || (key == "Priority" && GroupOrderChanged) ) continue;
				GraphDocument.WriteField( writer, key, value );
			}
			writer.WriteEndObject();
		}
	}
}
