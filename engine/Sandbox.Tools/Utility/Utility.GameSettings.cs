using Sandbox.DataModel;
using System;
using System.Globalization;

namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// The loaded code's convars marked <see cref="ConVarFlags.GameSetting"/>, each as a <see cref="GameSetting"/> to start
	/// from - type, title, group, range and default taken from the property. The default is its
	/// <see cref="DefaultValueAttribute"/>, or else its current value. In the order they're declared.
	/// </summary>
	public static List<GameSetting> GetGameSettingConVars()
	{
		return EditorTypeLibrary.GetMembersWithAttribute<ConVarAttribute>()
			.Where( x => x.Attribute is not ConCmdAttribute && x.Attribute.Flags.HasFlag( ConVarFlags.GameSetting ) )
			.Where( x => x.Member is PropertyDescription )
			.OrderBy( x => x.Member.Group )
			.ThenBy( x => x.Member.Order )
			.ThenBy( x => x.Member.SourceFile )
			.ThenBy( x => x.Member.SourceLine )
			.Select( x => GameSettingFor( (PropertyDescription)x.Member, x.Attribute ) )
			.DistinctBy( x => x.Name, StringComparer.OrdinalIgnoreCase )
			.ToList();
	}

	static GameSetting GameSettingFor( PropertyDescription property, ConVarAttribute convar )
	{
		var type = property.PropertyType;
		var defaultValue = property.GetCustomAttribute<DefaultValueAttribute>()?.Value ?? property.GetValue( null );

		var setting = new GameSetting
		{
			Name = convar.Name ?? property.Name,
			Title = property.Title,
			Group = property.Group,
			Type = GameSetting.Kind.Text,
			Default = Convert.ToString( defaultValue, CultureInfo.InvariantCulture ) ?? ""
		};

		if ( type == typeof( bool ) )
		{
			setting.Type = GameSetting.Kind.Toggle;
			setting.Default = setting.Default.ToBool() ? "1" : "0";
		}
		else if ( type.IsEnum )
		{
			setting.Type = GameSetting.Kind.Choice;
			setting.Options = EditorTypeLibrary.GetEnumDescription( type )
				.Select( x => new GameSetting.Option { Value = x.Name, Title = x.Title, Icon = x.Icon } )
				.ToList();
		}
		else if ( type == typeof( int ) || type == typeof( float ) || type == typeof( double ) )
		{
			setting.Type = GameSetting.Kind.Number;

			if ( property.GetCustomAttribute<RangeAttribute>() is { } range )
			{
				setting.Min = range.Min;
				setting.Max = range.Max;
			}
			else
			{
				setting.Min = convar.MinValue ?? setting.Min;
				setting.Max = convar.MaxValue ?? setting.Max;
			}

			if ( property.GetCustomAttribute<StepAttribute>() is { } step )
				setting.Step = step.Step;
		}

		return setting;
	}
}
