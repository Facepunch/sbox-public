global using Sandbox.Diagnostics;
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Reflection;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo( "Sandbox.Test.Unit" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.NetSim" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Integration" )]
[assembly: InternalsVisibleTo( "Sandbox.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Graphics" )]
[assembly: InternalsVisibleTo( "Sandbox.Mounting" )]
[assembly: InternalsVisibleTo( "Sandbox.AppSystem" )]
[assembly: InternalsVisibleTo( "Sandbox.Tools" )]
[assembly: InternalsVisibleTo( "Sandbox.Menu" )]
[assembly: InternalsVisibleTo( "Sandbox.GameInstance" )]
[assembly: InternalsVisibleTo( "Benchmark" )]



[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.UI" )]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.Desktop" )]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.Desktop.Test" )]
