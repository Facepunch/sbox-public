using System;
using System.Collections.Generic;
using System.Globalization;
using static Editor.ShaderGraph.PreviewKernel;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	// Built-in camera, lighting and viewport inputs only depend on the shader domain.
	private SurfaceCompiler( NodeDomain domain ) => (this.domain, surface) = (domain, this);
	internal static SurfaceCompiler ForInputs( NodeDomain domain ) => new( domain );

	internal PreviewProgram Program { get; private set; }

	/// <summary>Build the same validated graph as a normal preview. When every operation
	/// fits the shared shader, only its input data changes between edits.</summary>
	internal GraphShader BuildLivePreview( string node, string port )
	{
		if ( Sky ) return BuildPreview( node, port );
		Program = new( NodeCatalog.Preview( PostProcess ).Value );
		return BuildPreview( node, port );
	}

	/// <summary>
	/// Record the existing compiler's postorder traversal. Each texture row holds
	/// an operation and its operands, or a constant in the second texel.
	/// An unsupported operation or a full register file selects ordinary compilation.
	/// </summary>
	internal sealed class PreviewProgram( PreviewKernel kernel, PreviewProgram surface = null )
	{
		public BlendMode Blend { get; private set; }
		public GraphShader Shader => kernel.Shader;

		public struct Row
		{
			public Vector4 Op;
			public Vector4 Value;
		}

		// Grow on demand. A function emits into its caller, so only the root needs storage.
		private Row[] rows = surface == null ? new Row[32] : null;
		public ReadOnlySpan<Row> Data => rows.AsSpan( 0, count + 1 );

		private readonly Dictionary<string, int> registers = new();
		private readonly Dictionary<string, int> uniforms = surface?.uniforms ?? new();
		// The first two rows hold output indices. Row zero selects the basic
		// material channels. Row one holds displacement and advanced lighting.
		private int count = 1;
		private bool valid = true;
		private int one;

		private int One()
		{
			if ( surface != null ) return surface.One();
			if ( one != 0 ) return one;
			one = Allocate();
			rows[one].Value = new Vector4( 1 );
			return one;
		}

		public void Inspect( Value value )
		{
			var target = new Vector4( Register( value ), One(), value.Width, 0 );
			rows[0].Op = target;
		}

		public void Set( string name, PreviewValue value )
		{
			if ( uniforms.TryGetValue( name, out int index ) )
				rows[index].Value = value.Width == 1 ? new Vector4( value.Components.x ) : value.Components;
		}

		private int Allocate()
		{
			if ( count == Capacity - 1 ) { valid = false; return 0; }
			if ( count + 1 == rows.Length ) Array.Resize( ref rows, rows.Length * 2 );
			return ++count;
		}

		// Each unique sampler is one constant shared by the graph and its functions.
		private Dictionary<Sampler, int> samplers;

		private int SamplerSlot( Sampler sampler )
		{
			if ( surface != null ) return surface.SamplerSlot( sampler );
			samplers ??= new();
			if ( samplers.TryGetValue( sampler, out int slot ) ) return slot;

			slot = Allocate();
			samplers.Add( sampler, slot );
			return slot;
		}

		// Resolve device-specific indices once on the editor thread, before the first upload.
		public void BindSamplers()
		{
			if ( samplers == null ) return;
			foreach ( var (sampler, slot) in samplers )
			{
				ref var data = ref rows[slot].Value;
				data.x = sampler.State.Index;
				if ( sampler.HardwareAddressing ) continue;
				data.y = (int)sampler.U;
				data.z = (int)sampler.V;
				data.w = 1;
			}
		}

		private List<(Sandbox.StringToken Field, int Slot, bool Srgb)> textures;

		public int Uniform( string field )
		{
			int index = Allocate();
			uniforms.Add( field, index );
			return index;
		}

		public void Texture( string field, bool srgb ) =>
			(textures ??= new()).Add( (field, Uniform( field ), srgb) );

		// Vulkan's BindlessTable.SetTexture pairs each linear Texture.Index with its sRGB view.
		private const int SrgbViewOffset = 1;

		// Streaming and hotload can replace the GPU view of a bound texture.
		public bool UpdateTextures( Sandbox.RenderAttributes attributes )
		{
			if ( textures == null ) return false;
			bool changed = false;
			foreach ( var (field, slot, srgb) in textures )
			{
				var texture = attributes.GetTexture( field );
				int index = texture is { IsValid: true } ? texture.Index + (srgb ? SrgbViewOffset : 0) : 0;
				if ( rows[slot].Value.x == index ) continue;
				rows[slot].Value.x = index;
				changed = true;
			}
			return changed;
		}

		private int Emit( string operation, int width, ReadOnlySpan<int> inputs )
		{
			if ( body != null ) return Local( new( operation, width, inputs.ToArray() ) );
			if ( !kernel.Operations.TryGetValue( operation, out int code ) )
			{
				valid = false;
				return 0;
			}
			int index = Allocate();
			rows[index].Op.x = code;
			rows[index].Value.w = width;
			for ( int i = 0; i < inputs.Length; i++ )
			{
				if ( i < 3 ) rows[index].Op[i + 1] = inputs[i];
				else rows[index].Value[i - 3] = inputs[i];
			}
			return index;
		}

		// A function is visited once, before its callers' inputs are known. Keep its
		// operations in order and substitute the arguments at each call. Uniforms
		// already have surface registers. Only local results need remapping.
		private readonly record struct Step( string Operation, int Width, int[] Inputs, ShaderInput Argument = null );
		private readonly List<Step> body = surface == null ? null : new();
		private int returnSlot;

		public PreviewProgram Function() => new( kernel, surface ?? this );

		private int Local( Step step )
		{
			if ( body.Count == Capacity ) { valid = false; return 0; }
			body.Add( step );
			return Capacity + body.Count - 1;
		}

		public void Parameter( Value parameter, ShaderInput argument ) =>
			registers[parameter.Expression] = Local( new( null, argument.Width, [], argument ) );

		public void Return( Value value, int width, NumberKind kind ) => returnSlot = Convert( value, width, kind );

		private int Convert( Value value, int width, NumberKind kind = NumberKind.Float )
		{
			if ( kind == NumberKind.Float && value.Width == width ) return Register( value );
			var op = kind switch { NumberKind.Bool => "CastBool", NumberKind.Int => "CastInt", _ => "Cast" };
			return Emit( op, width, [Register( value )] );
		}

		public void Cast( Value from, Value to, NumberKind kind ) => registers[to.Expression] = Convert( from, to.Width, kind );

		private int Inline( PreviewProgram function, SurfaceCompiler compiler, GraphNode call )
		{
			if ( function == null || !function.valid ) return -1;
			Span<int> locals = stackalloc int[function.body.Count];
			Span<int> inputs = stackalloc int[6];
			for ( int i = 0; i < locals.Length; ++i )
			{
				var step = function.body[i];
				if ( step.Argument is {} argument )
				{
					locals[i] = Convert( compiler.Operand( call, argument ), argument.Width, argument.Kind );
					continue;
				}
				for ( int j = 0; j < step.Inputs.Length; ++j )
				{
					int slot = step.Inputs[j];
					inputs[j] = slot < Capacity ? slot : locals[slot - Capacity];
				}
				locals[i] = Emit( step.Operation, step.Width, inputs[..step.Inputs.Length] );
			}
			int result = function.returnSlot;
			return result < Capacity ? result : locals[result - Capacity];
		}

		private int Register( Value value )
		{
			if ( registers.TryGetValue( value.Expression, out int index ) || uniforms.TryGetValue( value.Expression, out index ) ) return index;
			if ( value.Expression == "0.0" ) return 0;
			if ( value.Expression == "1.0" ) return One();
			if ( value.Expression == SurfaceNodes.Normal.DefaultCode ) return registers[value.Expression] = Emit( "WorldNormal", 3, [] );
			if ( value.Expression == SurfaceNodes.View.DefaultCode ) return registers[value.Expression] = Emit( "ViewDirection", 3, [] );
			if ( value.Expression is "i.Uv" or "float3( i.Uv, 0.0 )" )
				return registers[value.Expression] = Emit( "UV0", 2, [] );
			// Unwired optional inputs can supply literal defaults, such as half roughness.
			if ( value.Width == 1 && float.TryParse( value.Expression, NumberStyles.Float, CultureInfo.InvariantCulture, out float number ) )
			{
				var root = surface ?? this;
				int slot = root.Allocate();
				root.rows[slot].Value = new Vector4( number );
				return registers[value.Expression] = slot;
			}
			valid = false;
			return 0;
		}

		public void Component( Value source, int channel, Value result )
		{
			if ( channel >= source.Width || source.Width == 1 ) return;
			registers[result.Expression] = Emit( "Component", 1, [Register( source ), 0, 0, channel] );
		}

		public bool Record( SurfaceCompiler compiler, GraphNode node, NodeDefinition definition, string output, Value expression, Value result, PreviewProgram function )
		{
			if ( !valid ) return false;
			if ( registers.ContainsKey( result.Expression ) ) return true;
			if ( registers.TryGetValue( expression.Expression, out int existing ) || uniforms.TryGetValue( expression.Expression, out existing ) )
			{
				registers[result.Expression] = existing;
				return true;
			}

			int slot = definition == null ? Inline( function, compiler, node ) :
				new Instruction( this, compiler, node, definition ).Write( output, result.Width );
			if ( slot < 0 || !valid ) return false;
			registers[result.Expression] = slot;
			return true;
		}

		// Most nodes use their declared parameters, toggle and choices in signature order.
		// The remaining operations have implicit stage inputs or resource operands.
		private readonly struct Instruction( PreviewProgram program, SurfaceCompiler compiler, GraphNode node, NodeDefinition type )
		{
			private int Read( string port ) => program.Register( compiler.Input( node, port ) );
			private int Operand( ShaderInput input ) => program.Register( compiler.Operand( node, input ) );
			private int Option( string port, string owner = null ) => program.uniforms[compiler.PreviewBindings[(owner ?? node.Id, port)]];
			private int Emit( string key, int width, ReadOnlySpan<int> inputs = default ) => program.Emit( key, width, inputs );

			private int Input( string port, string fallback, int width = 3 ) =>
				compiler.ConnectedInput( node, port ) is {} value ? program.Register( value ) : Emit( fallback, width );

			public int Write( string output, int width )
			{
				var key = type.Name;
				if ( type.IsContextInput ) return Emit( key + output, width );
				if ( type.Operation != null || type.UnaryOperations != null ) return Call( width );
				switch ( key )
				{
					case "CombineVector" or "TextureCoord" or "RemapValue" or "TileAndOffset" or "Compare" or "Blend" or "ScreenCoordinate" or "SwizzleVector":
						return Call( width );
					case "VertexColor":
						return Emit( width == 1 ? "VertexAlpha" : key, width );
					case "VertexPaint":
						return Emit( key + output, width );
					case "Depth":
						return Emit( key, width, [Input( "UV", "ScreenPosition", 2 ), Option( CameraNodes.DepthUnits.Name )] );
					case "LinearDepth":
						return Emit( key, width, [Input( "UV", "ScreenPosition", 2 )] );
					case "SceneColor":
						if ( output != "Result" ) return Emit( "Component", 1, [Emit( "SceneSize", 4 ), 0, 0, SceneSizeChannel( output )] );
						return Emit( key, width, [Input( "Coords", "SceneUV", 2 ), Option( SceneAddressModes[0].Name ), Option( SceneAddressModes[1].Name )] );
					case "ColorRamp":
						return Emit( key, width, [Operand( RampFactor ), Option( "Gradient" )] );
					case "AppendVector":
						var first = compiler.Input( node, "A" );
						return Emit( "Append" + first.Width, width, [program.Register( first ), Read( "B" )] );
					case "ScreenPosition":
						if ( output == "Raw" ) return Emit( "ScreenRaw", 4 );
						if ( output is "Z" or "W" ) return Emit( "Component", 1, [Emit( key, 4 ), 0, 0, output == "Z" ? 2 : 3] );
						return Emit( key, width );
					case "TangentViewVector":
						int incident = compiler.ConnectedInput( node, "WorldPosition" ) is {} world ?
							Emit( "Incident", 3, [program.Register( world )] ) : Emit( "NegativeView", 3 );
						return Emit( key, 3, [Input( "TangentUWs", "WorldTangentU" ), Input( "TangentVWs", "WorldTangentV" ),
							Input( "WorldNormal", "WorldNormal" ), incident] );
					case "TransformNormal":
						if ( compiler.vertexStage ) return -1;
						if ( node.Source( "Input" ) == null ) return Emit( "DefaultNormal", 3, [Option( NormalTo.Name )] );
						return Emit( key, 3, [Read( "Input" ), Option( Decode.Name ), Option( NormalFrom.Name ), Option( NormalTo.Name )] );
					case "MultiSwitch" or "MultiSwitchReference":
						var owner = node.ParameterSource == null ? node : compiler.graph.FindNodeOrDefault( node.ParameterSource );
						var ports = owner.MultiSwitch.Inputs;
						var selector = Option( "Default", owner.Id );
						int selected = program.Convert( compiler.Input( node, ports[0] ), width );
						for ( int i = 1; i < ports.Length; i++ )
						{
							int matches = Emit( "Compare", 1, [selector, program.Register( new( Number( i ) ) ), 0] );
							int value = program.Convert( compiler.Input( node, ports[i] ), width );
							selected = Emit( "Select", width, [value, selected, matches] );
						}
						return selected;
					case "Branch" or "BranchReference" or "Select":
						return Emit( "Select", width, [Read( "True" ), Read( "False" ), Predicate()] );
					case "Fresnel":
						return Emit( node.Source( "Direction" ) == null ? key : "FresnelDirection", width,
							[Input( "Normal", "WorldNormal" ), Input( "Direction", "ViewDirection" ), Operand( FresnelPower )] );
					case "OneMinus":
						return Emit( key, width, [Read( "In" )] );
					case "Reroute":
						return Read( "Input" );
					case "ComponentMask":
						var input = compiler.Input( node, "Input" );
						var channels = ChannelNodes.ReadMask( node );
						Span<int> parts = stackalloc int[4];
						for ( int i = 0; i < width; i++ )
							parts[i] = Component( input, "XYZW".IndexOf( channels[i] ) );
						return width == 1 ? parts[0] : Emit( "CombineVector", width, parts[..width] );
					case "SplitVector":
						return Component( compiler.Input( node, "Input" ), Array.IndexOf( type.Outputs, output ) );
					case "TextureTriplanar" or "NormapMapTriplanar" or "TextureSampler" or "TextureSamplerReference" or "TextureCube" or "TextureCubeReference":
						return Sample( width );
					default:
						return type.Inputs.Length == 0 ? Emit( key, width ) : -1;
				}
			}

			private int Component( Value source, int lane )
			{
				if ( lane >= source.Width ) return 0;
				return source.Width == 1 ? program.Register( source ) : Emit( "Component", 1, [program.Register( source ), 0, 0, lane] );
			}

			private int Call( int width )
			{
				var key = type.Name;
				Span<int> args = stackalloc int[6];
				int length = 0;
				if ( key == "TileAndOffset" ) args[length++] = Input( "Coords", "UV0", 2 );
				if ( type.UnaryOperations != null || key == "SwizzleVector" ) args[length++] = Read( "Input" );

				int count = key == "CombineVector" ? width : type.Parameters?.Length ?? 0;
				if ( length + count + type.Choices.Length + (type.Toggle == null ? 0 : 1) > args.Length ) return -1;
				for ( int i = 0; i < count; ++i )
				{
					var operand = compiler.Operand( node, type.Parameters[i] );
					if ( i == 0 && type.Operation is ShaderIntrinsic { ScalarResult: true } or ShaderIntrinsic { Operation: "normalize" } )
						key += operand.Width;
					args[length++] = program.Register( operand );
				}

				if ( type.Toggle != null ) args[length++] = Option( type.Toggle.Name );
				foreach ( var choice in type.Choices ) args[length++] = Option( choice.Name );
				return Emit( key, width, args[..length] );
			}

			private int Predicate()
			{
				if ( type.Name == "Select" ) return Operand( Condition );
				var owner = node.ParameterSource ?? node.Id;
				if ( compiler.PreviewBindings.ContainsKey( (owner, Enabled.Name) ) ) return Option( Enabled.Name, owner );
				return Emit( "Compare", 1, [Operand( CompareA ), Operand( CompareB ), Option( Comparison.Name )] );
			}

			private int Sample( int width )
			{
				var owner = node.ParameterSource ?? node.Id;
				int sampler = program.SamplerSlot( compiler.surface.TextureSampler( node ) );
				if ( !compiler.PreviewBindings.TryGetValue( (owner, "Image"), out var field ) )
				{
					if ( !compiler.PostProcess || !node.TextureAttribute || node.TextureName != "ColorBuffer" ) return -1;
					return Emit( "g_tPostSceneColor", width, [Input( "Coords", "UV0", 2 ), 0, 0, sampler] );
				}

				int texture = program.uniforms[field];
				int processor = compiler.PostProcess ? 0 : Option( TextureProcessor.Name, owner );
				if ( type.Name is "TextureTriplanar" or "NormapMapTriplanar" )
				{
					return Emit( type.Name, width, [Input( "Coords", "ProjectionPosition" ), Input( "Normal", "ProjectionNormal" ), processor, texture, sampler] );
				}

				bool cube = type.Name is "TextureCube" or "TextureCubeReference";
				int coords = cube ? Input( "Coords", "ViewDirection" ) : Input( "Coords", "UV0", 2 );
				return Emit( cube ? "TextureCube" : "TextureSampler", width, [coords, processor, texture, sampler] );
			}
		}

		public void BeginVertex()
		{
			registers.Clear();
			rows[1].Op.y = count + 1;
		}

		public bool Displace( Value offset )
		{
			int slot = Register( offset );
			rows[1].Op.x = slot;
			rows[1].Op.w = count;
			return valid;
		}

		// Capture each material input as the compiler resolves it. Function returns and
		// ordinary material sockets then use exactly the same values as the saved shader.
		public void Output( string port, Value value )
		{
			int slot = Register( value );
			switch ( port )
			{
				case "Albedo": rows[0].Op.x = slot; break;
				case "Opacity": rows[0].Op.y = slot; break;
				case "Emission": rows[0].Op.z = slot; break;
				case "Roughness": rows[0].Value.x = slot; break;
				case "Metalness": rows[0].Value.y = slot; break;
				case "AmbientOcclusion": rows[0].Value.z = slot; break;
				case "Normal": rows[0].Value.w = slot; break;
				// Keep register zero (a wired zero) distinct from an absent lighting input.
				case "Transmission": rows[1].Value.x = slot + 1; break;
				case "BentNormal": rows[1].Value.y = slot + 1; break;
				case "TwoLobeSpecularRatio": rows[1].Value.z = slot + 1; break;
				case "SecondLobeRoughness": rows[1].Value.w = slot + 1; break;
			}
		}

		public bool Finish( bool lit, BlendMode blend = BlendMode.Opaque )
		{
			Blend = blend;
			// Zero selects unlit. Lit surfaces store the normal register plus one.
			if ( lit ) rows[0].Value.w++;
			// Zero disables cutout coverage while preserving the output's opacity.
			if ( blend == BlendMode.Masked ) rows[1].Op.z = 0.5f;
			rows[0].Op.w = count;
			return valid;
		}
	}
}
