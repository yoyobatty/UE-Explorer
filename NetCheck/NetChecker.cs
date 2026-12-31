#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace NetCheck
{
    public enum Severity { Error, Warning, Hint }

    public class Finding
    {
        public string Rule, Message, Fix;
        public Severity Severity;
        public ScriptClass Class;
        public int Pos, Length;
        /// <summary>True if this can be added to a replication block in this class.</summary>
        public bool CanReplicate = true;
        public int Line => Class.LineOf( Pos );
        /// <summary>Short description for lists.</summary>
        public string Title => Titles.TryGetValue( Rule, out string title ) ? title : Rule;

        public static ICollection<string> Rules => Titles.Keys;

        private static readonly Dictionary<string, string> Titles = new Dictionary<string, string>
        {
            { "needs-replication", "clients never get this value" },
            { "needs-server-function", "the server never gets this change" },
            { "not-in-block", "isn't in a replication block" },
            { "call-does-nothing", "this call does nothing online" },
            { "lost-simulated", "lost its simulated, clients skip it" },
            { "exec-does-nothing", "does nothing online" },
            { "effect-only-on-server", "players don't see this effect" },
            { "no-game-on-clients", "clients have no Level.Game" },
            { "no-return-value", "the answer never comes back" },
            { "no-owner", "nobody owns this actor" },
            { "never-sent", "never gets sent" },
            { "wrong-way", "variables can't go to the server" },
            { "dynamic-array", "dynamic arrays never replicate" },
            { "needs-simulated", "gets sent, but the client skips it" },
            { "array-parameter", "arrays don't make it to the other side" },
            { "function-condition", "this condition doesn't work for functions" },
            { "no-netnotify", "never gets called without bNetNotify" },
            { "too-early", "clients don't have this value yet" },
            { "rounded-vector", "gets rounded to whole numbers" },
            { "struct-member", "changing one part doesn't send it" },
            { "zero-config", "clients miss it when it's 0 or False" },
            { "initial-only", "later changes never get sent" },
            { "not-an-actor", "only actors can replicate" },
            { "spawns-twice", "clients get two of these" },
            { "owner-misses-sound", "the player who owns it never hears this" },
            { "runs-twice", "clients do this twice" },
            { "counts-apart", "clients miss this change" },
            { "pawn-timer", "doesn't run on other players' pawns" },
            { "no-local-player", "a dedicated server has no local player" },
            { "not-in-packages", "clients don't download this package" },
            { "cut-chain", "stops the mutators after it" },
            { "missing-super", "skips what the parent class does" },
            { "slow-every-frame", "slow, and it runs every frame" },
            { "dead-exec", "the console never finds this" },
            { "endless-loop", "can hang the game" },
            { "default-value", "UCC reads this value wrong" }
        };

        /// <summary>Related locations, e.g. where the server sets the variable.</summary>
        public List<(ScriptClass Class, int Pos, string Text)> Related = new List<(ScriptClass, int, string)>();
    }

    /// <summary>
    /// Finds code that works offline but not online, i.e. missing replication statements and
    /// replication statements that don't work. See AActor::ProcessRemoteFunction (UnScript.cpp).
    /// </summary>
    public partial class NetChecker
    {
        private class Access
        {
            public ScriptFunction In;
            public ScriptVar Var;
            public int Token;
            public bool IsRead, IsWrite, IsForeign;
            /// <summary>True if this writes to a member (Thing.X) instead of the variable itself.</summary>
            public bool IsMember;
            /// <summary>The expression before the dot, e.g. Weapon in Weapon.Ammo.</summary>
            public Access Via;
        }

        private class Call
        {
            public ScriptFunction In, Target;
            public string Name;
            public ScriptClass On;
            public int Token;
            public bool IsForeign, IsSuper, UsesResult;
            public Access Via;
        }

        private readonly Func<string, string, ScriptClass> _Find;
        private readonly Dictionary<string, ScriptClass> _Classes = new Dictionary<string, ScriptClass>();
        private readonly Dictionary<string, Dictionary<string, ScriptVar>> _Structs = new Dictionary<string, Dictionary<string, ScriptVar>>();
        private readonly List<ScriptClass> _Loaded = new List<ScriptClass>();
        private readonly Dictionary<ScriptClass, Sides[]> _Sides = new Dictionary<ScriptClass, Sides[]>();
        private readonly Dictionary<ScriptClass, Sides[]> _Matters = new Dictionary<ScriptClass, Sides[]>();
        private readonly Dictionary<ScriptFunction, Sides> _Runs = new Dictionary<ScriptFunction, Sides>();
        private readonly List<Access> _Accesses = new List<Access>();
        private readonly List<Call> _Calls = new List<Call>();
        private readonly List<(ScriptFunction In, ScriptClass Class, int Token, bool HasOwner)> _Spawns = new List<(ScriptFunction, ScriptClass, int, bool)>();
        private readonly HashSet<ScriptClass> _SetsRemoteRole = new HashSet<ScriptClass>(), _SetsOwner = new HashSet<ScriptClass>();

        // These only exist on clients and listen servers
        private static readonly string[] ClientFamilies = { "hud", "interaction", "guicomponent", "localmessage", "playerinput", "guicontroller", "console", "scoreboard", "fontinfo", "menu" };
        // The engine only calls these on clients
        private static readonly HashSet<string> ClientEvents = new HashSet<string>
        {
            "renderoverlays", "postnetreceive", "vehiclestatereceived", "rendertexture", "postrender", "postrender2d", "prerender", "drawhud", "clienttrigger",
            "displaydebug", "playertick", "playerinput", "initinputsystem", "clientvehiclerendering", "drawvehiclehud", "newdrawweaponinfo", "drawweaponinfo", "replicatedevent"
        };
        // Pathfinding is only used by bots
        private static readonly HashSet<string> ServerEvents = new HashSet<string> { "specialhandling", "specialcost", "suggestmovepreparation", "proceedwithmove", "possessedby",
            "lockonwarning", "takewaterdamage", "breathtimer", "attemptfire", "takedamage", "hearnoise", "seeplayer", "seemonster", "enemynotvisible" };
        // Called by the HUD. We need to list these because the stock HUD only gets loaded if the package references it.
        private static readonly HashSet<string> HudAsks = new HashSet<string> { "chargebar", "getammocount", "wantszoomfade" };
        private static readonly HashSet<string> StartEvents = new HashSet<string> { "prebeginplay", "beginplay", "postbeginplay", "postnetbeginplay", "setinitialstate", "reset" };
        private static readonly string[] Owned = { "controller", "pawn", "inventory", "playerreplicationinfo", "linkedreplicationinfo" };
        private static readonly string[] Effects = { "emitter", "xemitter", "effects", "projector" };

        /// <param name="find">Finds a class by its lower case package and class name. Returns null if there is no such class. Package can be null.</param>
        public NetChecker( Func<string, string, ScriptClass> find )
        {
            _Find = find;
        }

        private ScriptClass Find( string name )
        {
            if( string.IsNullOrEmpty( name ) ) return null;
            if( _Classes.TryGetValue( name, out var known ) ) return known;
            return _Classes[name] = _Find( null, name );
        }

        private ScriptClass ParentOf( ScriptClass c )
        {
            var parent = Find( c.Parent );
            // class Pawn extends Engine.Pawn
            if( c.ParentPackage != null && parent != null && !c.ParentPackage.Equals( parent.Package, StringComparison.OrdinalIgnoreCase ) )
            {
                return _Find( c.ParentPackage.ToLowerInvariant(), c.Parent ) ?? (parent == c ? null : parent);
            }
            return parent;
        }

        private static readonly ScriptClass[] NoClasses = new ScriptClass[0];
        private readonly Dictionary<ScriptClass, ScriptClass[]> _Chains = new Dictionary<ScriptClass, ScriptClass[]>();
        private readonly Dictionary<ScriptClass, HashSet<string>> _Families = new Dictionary<ScriptClass, HashSet<string>>();
        private readonly Dictionary<ScriptClass, bool> _Networked = new Dictionary<ScriptClass, bool>();
        private readonly Dictionary<ScriptClass, Dictionary<string, ScriptFunction[]>> _Functions = new Dictionary<ScriptClass, Dictionary<string, ScriptFunction[]>>();

        /// <summary>Returns the class and its parents, starting with the class itself.</summary>
        private ScriptClass[] Chain( ScriptClass c )
        {
            if( c == null ) return NoClasses;
            if( _Chains.TryGetValue( c, out var chain ) ) return chain;
            var list = new List<ScriptClass>();
            for( var x = c; x != null && !list.Contains( x ); x = ParentOf( x ) ) list.Add( x );
            // We might not have the source of the last parent, but we still know its name
            _Families[c] = new HashSet<string>( list.Select( x => x.Name ).Concat( list.Where( x => x.Parent != null ).Select( x => x.Parent ) ) );
            return _Chains[c] = list.ToArray();
        }

        private bool IsA( ScriptClass c, params string[] names )
        {
            if( c == null ) return false;
            Chain( c );
            var family = _Families[c];
            foreach( string name in names ) if( family.Contains( name ) ) return true;
            return false;
        }
        private string Default( ScriptClass c, string name ) => Chain( c ).Select( x => x.Defaults.TryGetValue( name, out string v ) ? v : null ).FirstOrDefault( v => v != null );
        private ScriptVar FindVar( ScriptClass c, string name ) => Chain( c ).Select( x => x.Vars.TryGetValue( name, out var v ) ? v : null ).FirstOrDefault( v => v != null );
        private ReplicatedName FindReplicated( ScriptClass c, string name ) => Chain( c ).Select( x => x.Replicated.TryGetValue( name, out var r ) ? r : null ).FirstOrDefault( r => r != null );

        private ScriptFunction FindFunction( ScriptClass c, string name, string state = null )
        {
            name = name.ToLowerInvariant();
            foreach( var x in Chain( c ) )
            {
                if( !_Functions.TryGetValue( x, out var functions ) )
                {
                    functions = _Functions[x] = x.Functions.Where( f => !f.IsStateCode ).GroupBy( f => f.Name.ToLowerInvariant() ).ToDictionary( g => g.Key, g => g.ToArray() );
                }
                if( !functions.TryGetValue( name, out var same ) ) continue;
                ScriptFunction global = null;
                foreach( var f in same )
                {
                    if( f.State == null ) global = f;
                    else if( f.State == state ) return f;
                }
                if( global != null ) return global;
            }
            return null;
        }

        /// <summary>Checks if the server replicates this actor to clients.</summary>
        private bool IsNetworked( ScriptClass c )
        {
            if( _Networked.TryGetValue( c, out bool known ) ) return known;
            bool networked = GetNetworked( c );
            // We haven't parsed all of the functions we need yet, so don't cache the result
            if( _AllRead ) _Networked[c] = networked;
            return networked;
        }

        private bool _AllRead;

        private bool GetNetworked( ScriptClass c )
        {
            // MessagingSpectators are server-side players for the web admin. DamageTypes never get spawned.
            if( !IsA( c, "actor" ) || IsClientOnly( c ) || IsA( c, "messagingspectator", "damagetype" ) ) return false;
            // The login code sets the RemoteRole for players
            if( IsA( c, "playercontroller" ) ) return true;
            string role = Default( c, "remoterole" );
            return role != null && role != "role_none" || Chain( c ).Any( _SetsRemoteRole.Contains );
        }

        private bool IsClientOnly( ScriptClass c ) => IsA( c, ClientFamilies );
        private bool IsServerOnly( ScriptClass c ) => IsA( c, "gameinfo", "gamerules", "aicontroller", "accesscontrol", "mutator", "messagingspectator", "webapplication", "xwebquery" ) && !IsNetworked( c );
        // Autonomous proxies can also run non-simulated functions
        private bool IsAutonomous( ScriptClass c ) => IsA( c, "playercontroller", "pawn" ) && !IsMonster( c );

        private readonly Dictionary<ScriptClass, bool> _Monsters = new Dictionary<ScriptClass, bool>();

        /// <summary>Checks if this is a pawn that players never control.</summary>
        private bool IsMonster( ScriptClass c )
        {
            if( c == null || !IsA( c, "pawn" ) ) return false;
            if( _Monsters.TryGetValue( c, out bool known ) ) return known;
            string brain = Default( c, "controllerclass" )?.Trim( '\'' ).Split( '\'', '.' ).Last();
            return _Monsters[c] = IsA( c, "monster" )
                || !IsA( c, "vehicle" ) && !IsPlayed( c ) && brain != null && brain != "aicontroller" && (brain == "none" || IsA( Find( brain ), "aicontroller" ) && !IsA( Find( brain ), "bot" ));
        }

        /// <summary>Checks if a GameInfo uses this class for players, or if it has exec functions.</summary>
        private bool IsPlayed( ScriptClass c )
        {
            _Players ??= new HashSet<string>( _Loaded.Select( x => x.Defaults.TryGetValue( "defaultplayerclassname", out string name ) ? name.Trim( '"' ).Split( '.' ).Last().ToLowerInvariant() : "" ) );
            return _Family[c].Any( x => _Players.Contains( x.Name ) )
                || Chain( c ).TakeWhile( x => !StockPawns.Contains( x.Name ) ).Any( x => x.Functions.Any( f => f.Flags.Contains( "exec" ) || !f.IsStateCode && DirectionOf( f ) == Direction.ToServer ) );
        }

        private HashSet<string> _Players;
        private static readonly HashSet<string> StockPawns = new HashSet<string> { "pawn", "unrealpawn", "xpawn" };

        /// <summary>UE3 has the reliable/unreliable and client/server keywords in the function declaration. The replication block only contains variables.</summary>
        private bool IsUnreal3 => Find( "worldinfo" ) != null;

        private Direction DirectionOf( ScriptFunction f )
        {
            if( f.Flags.Contains( "server" ) ) return Direction.ToServer;
            if( f.Flags.Contains( "client" ) ) return Direction.ToClient;
            return FindReplicated( f.Owner, f.Name.ToLowerInvariant() )?.Direction ?? Direction.None;
        }

        /// <summary>Missing parent classes of the classes we're checking.</summary>
        public SortedSet<string> MissingParents { get; } = new SortedSet<string>();

        /// <param name="classes">All classes that might use the checked classes, e.g. the rest of the package.</param>
        /// <param name="report">Classes to report on.</param>
        public List<Finding> Check( IEnumerable<ScriptClass> classes, ICollection<ScriptClass> report )
        {
            // Sort these so we always report the same line, even if we only check a single file
            classes = classes.OrderBy( c => c.Path, StringComparer.OrdinalIgnoreCase ).ThenBy( c => c.Name, StringComparer.Ordinal ).ToList();
            foreach( var c in classes ) _Classes[c.Name] = c;
            foreach( var c in classes.Where( report.Contains ) ) _Classes[c.Name] = c;
            _Whole.UnionWith( classes );
            foreach( var c in classes )
            {
                foreach( var x in Chain( c ) )
                {
                    if( !_Sides.ContainsKey( x ) ) Load( x );
                }
            }
            foreach( var c in _Loaded ) foreach( var f in c.Functions ) ReadFunction( f );
            _AllRead = true;
            FindSides( report );

            var findings = new List<Finding>();
            foreach( var c in report )
            {
                var top = Chain( c ).Last();
                if( top.Parent != null && top.Parent != "object" && top.Parent != top.Name ) MissingParents.Add( top.Parent );
                CheckReplicationBlock( c, findings );
                CheckSimulated( c, findings );
                CheckNames( c, findings );
                CheckTraffic( c, findings );
            }
            CheckVariables( report, findings );
            CheckCalls( report, findings );
            CheckSpawns( report, findings );
            CheckSentValues( report, findings );
            CheckOtherSpawns( report, findings );
            CheckOwnedSounds( report, findings );
            CheckStarts( report, findings );
            CheckCounters( report, findings );
            CheckPackages( report, findings );
            // Don't report function calls on Level.Game twice
            var games = new HashSet<(ScriptClass, int)>( findings.Where( f => f.Rule == "no-game-on-clients" ).Select( f => (f.Class, f.Line) ) );
            findings.RemoveAll( f => f.Rule == "call-does-nothing" && games.Contains( (f.Class, f.Line) ) );
            return findings.Where( f => !IsMuted( f ) ).OrderBy( f => f.Class.Path ).ThenBy( f => f.Pos ).ToList();
        }

        private void Load( ScriptClass c )
        {
            _Loaded.Add( c );
            foreach( var s in c.Structs ) if( !_Structs.ContainsKey( s.Key ) ) _Structs[s.Key] = s.Value;
            ReadSides( c, null );
        }

        private void ReadSides( ScriptClass c, Func<ScriptFunction, int, Sides> canBeSet )
        {
            if( !_Sides.TryGetValue( c, out var sides ) )
            {
                sides = _Sides[c] = new Sides[c.Tokens.Length];
                _Matters[c] = new Sides[c.Tokens.Length];
            }
            ScriptFunction current = null;
            var reader = new SideReader( c, sides, canBeSet == null ? _Matters[c] : null, canBeSet == null ? (Func<int, Sides>)null : i => canBeSet( current, i ) ) { IsAlone = _Alone.Contains( c ) };
            if( canBeSet != null ) reader.Answer = ( from, to ) => AnswerOf( c, from, to );
            foreach( var f in c.Functions )
            {
                current = f;
                reader.Read( f.From, f.To, f.IsStateCode );
            }
        }

        private Dictionary<(ScriptClass, int), Call> _CallAt;
        private readonly List<ScriptFunction> _Reading = new List<ScriptFunction>();
        private int _Circle = int.MaxValue;
        private readonly Dictionary<ScriptFunction, (Sides True, Sides False)> _Answers = new Dictionary<ScriptFunction, (Sides, Sides)>();
        private static readonly (Sides True, Sides False) Anything = (Sides.Both, Sides.Both);

        /// <summary>IsDebugModeAllowed() is a wrapper for Level.NetMode == NM_Standalone.</summary>
        private (Sides True, Sides False)? AnswerOf( ScriptClass c, int from, int to )
        {
            int last = -1;
            for( int i = from; i < to; ++i )
            {
                if( c.Tokens[i].Is( "(" ) || c.Tokens[i].Is( "[" ) )
                {
                    last = i - 1;
                    i = c.Close( i );
                }
                else if( c.Tokens[i].Kind == TokenKind.Symbol && !c.Tokens[i].Is( "." ) ) return null;
            }
            if( last < from || !_CallAt.TryGetValue( (c, last), out var call ) || call.Target == null ) return null;
            var targets = TargetsOf( call ).Take( 9 ).ToList();
            if( targets.Count == 0 || targets.Count > 8 ) return null;
            var all = (True: Sides.Nowhere, False: Sides.Nowhere);
            foreach( var target in targets )
            {
                var one = AnswerOf( target );
                // Skipped functions return False
                var runs = call.IsForeign || target.IsStatic ? Sides.Both : CanRun( target );
                all = (all.True | one.True & runs, all.False | one.False | ~runs & Sides.Both);
            }
            return all;
        }

        private (Sides True, Sides False) AnswerOf( ScriptFunction f )
        {
            if( f.IsNative || f.IsEmpty || f.ReturnType != "bool" || f.To - f.From > 80 || !_Whole.Contains( f.Owner ) ) return Anything;
            // Mods can override these hooks and reassign delegates
            if( f.Flags.Contains( "delegate" ) || f.To - f.From <= 3 && !f.IsStatic && !f.Flags.Contains( "final" ) && !f.Flags.Contains( "private" ) ) return Anything;
            if( _Answers.TryGetValue( f, out var known ) ) return known;
            int open = _Reading.IndexOf( f );
            if( open >= 0 )
            {
                _Circle = Math.Min( _Circle, open );
                return Anything;
            }
            int at = _Reading.Count;
            _Reading.Add( f );
            var c = f.Owner;
            var reader = new SideReader( c, new Sides[c.Tokens.Length], null, i => CanBeSet( f, i ) ) { IsAlone = _Alone.Contains( c ), Answer = ( from, to ) => AnswerOf( c, from, to ) };
            reader.Read( f.From, f.To, false );
            _Reading.RemoveAt( at );
            // Recursive calls. Stop here because we're already evaluating this function
            bool isCircle = _Circle <= at;
            if( _Circle >= at ) _Circle = int.MaxValue;
            return _Answers[f] = isCircle ? Anything : (reader.ReturnsTrue, reader.ReturnsFalse);
        }

        private Sides CanBeSet( ScriptFunction f, int i )
        {
            string name = f.Owner.Tokens[i].Text;
            return f.Locals.ContainsKey( name ) ? PossibleLocal( f, name ) : FindVar( f.Owner, name ) is { } v ? Possible( v ) : Sides.Both;
        }

        /// <summary>Checks for a "netcheck: ok" comment on this line or the line above it.</summary>
        private static bool IsMuted( Finding f )
        {
            string s = f.Class.Source;
            var ends = new[] { '\n', '\r' };
            int end = s.IndexOfAny( ends, f.Pos );
            int start = f.Pos == 0 ? 0 : s.LastIndexOfAny( ends, f.Pos - 1 ) + 1;
            if( HasOk( s.Substring( start, (end < 0 ? s.Length : end) - start ) ) ) return true;
            // Check for a separate comment on the line above
            string above = s.Substring( 0, start ).TrimEnd( ends );
            above = above.Substring( above.LastIndexOfAny( ends ) + 1 ).Trim();
            return above.StartsWith( "//" ) && HasOk( above );
        }

        private static bool HasOk( string line ) => line.IndexOf( "netcheck: ok", StringComparison.OrdinalIgnoreCase ) >= 0;

        #region Reading functions

        private static bool IsAssign( Token t ) => t.Is( "=" ) || t.Is( "+=" ) || t.Is( "-=" ) || t.Is( "*=" ) || t.Is( "/=" ) || t.Is( "$=" ) || t.Is( "@=" ) || t.Is( "++" ) || t.Is( "--" );

        private void ReadFunction( ScriptFunction f )
        {
            var tokens = f.Owner.Tokens;
            for( int i = f.From; i < f.To; ++i )
            {
                var t = tokens[i];
                // ArrayCount(X) does not access the elements
                if( t.Is( "arraycount" ) && i + 1 < f.To && tokens[i + 1].Is( "(" ) )
                {
                    i = f.Owner.Close( i + 1 );
                    continue;
                }
                bool starts = t.Kind == TokenKind.Word && !(i > f.From && tokens[i - 1].Is( "." ));
                if( starts ) ReadChain( f, i, f.To );
            }
        }

        /// <summary>Parses an expression such as A.B(C).D and registers all variables and function calls in it.</summary>
        private void ReadChain( ScriptFunction f, int start, int end )
        {
            var self = f.Owner;
            var tokens = self.Tokens;
            string TextAt( int at ) => at < tokens.Length ? tokens[at].Text : "";
            string type = null;         // class of the expression before the dot
            Access last = null, before = null;
            Call lastCall = null;
            bool isStatic = false, isSuper = false, isGlobal = false;
            int i = start;
            bool first = true;
            while( true )
            {
                var t = tokens[i];
                string name = t.Text;
                int next = i + 1;
                bool isCall = next < end && tokens[next].Is( "(" );
                int args = next;
                if( isCall ) next = self.Close( next ) + 1;
                var on = first || isSuper || isGlobal ? self : Find( type );
                string result = null;
                bool foreign = !first && !isSuper && !isGlobal;
                bool wasSuper = isSuper;
                var via = foreign ? before : null;
                before = null;
                bool wasGlobal = isGlobal;
                isSuper = isGlobal = false;
                Access access = null;
                lastCall = null;

                if( first && name == "class" && next < end && tokens[next].Kind == TokenKind.Name )
                {
                    result = tokens[next].Text.Split( '.' ).Last();
                    isStatic = true;
                    ++next;
                }
                // class<Weapon>( WeaponClass ).static.Something()
                else if( first && name == "class" && next + 3 < end && tokens[next].Is( "<" ) && tokens[next + 1].Kind == TokenKind.Word )
                {
                    int open = next + 2;
                    while( open + 1 < end && (tokens[open].Is( "." ) || tokens[open].Kind == TokenKind.Word) ) ++open;
                    if( !tokens[open].Is( ">" ) || !tokens[open + 1].Is( "(" ) ) return;
                    result = tokens[open - 1].Text;
                    isStatic = true;
                    next = self.Close( open + 1 ) + 1;
                }
                else if( first && next < end && tokens[next].Kind == TokenKind.Name ) return;    // Texture'Some.Thing'
                else if( first && name == "self" ) result = self.Name;
                else if( first && name == "super" )
                {
                    isSuper = true;
                    result = isCall ? TextAt( args + 1 ) : self.Parent;
                }
                else if( first && name == "global" ) isGlobal = true;
                else if( name == "default" || name == "static" || name == "const" )
                {
                    isStatic = true;
                    result = first ? self.Name : type;
                }
                else if( isCall )
                {
                    var target = on == null ? null : wasSuper ? FindFunction( type == self.Parent ? ParentOf( self ) : Find( type ), name ) : FindFunction( on, name, foreign || wasGlobal ? null : f.State );
                    if( target == null && first && Find( name ) != null ) result = name;     // typecast
                    else
                    {
                        result = target?.ReturnType;
                        if( name == "spawn" )
                        {
                            var spawned = SpawnedClass( f, args );
                            if( spawned != null && args + 4 < tokens.Length )
                            {
                                result = spawned.Name;
                                _Spawns.Add( (f, spawned, i, tokens[args + 2].Kind == TokenKind.Name && tokens[args + 3].Is( "," ) && !tokens[args + 4].Is( "," )) );
                            }
                            else if( args + 3 < end && tokens[args + 2].Is( "," ) && !tokens[args + 3].Is( "," ) )
                            {
                                // Spawn( FlameClass, self )
                                string made = f.Locals.TryGetValue( tokens[args + 1].Text, out string kind ) ? kind : FindVar( self, tokens[args + 1].Text )?.Type;
                                if( made != null && made.StartsWith( "class<" ) && Find( made.Substring( 6 ).TrimEnd( '>' ) ) is { } owned && _Whole.Contains( owned ) && owned.Name != "actor" ) _SetsOwner.Add( owned );
                            }
                        }
                        if( name == "setowner" ) _SetsOwner.Add( on ?? self );
                        // Handle X.static.Name(), but only if we know the class
                        if( !isStatic || target != null )
                        {
                            lastCall = new Call { In = f, Target = target, Name = name, On = on, Token = i, IsForeign = foreign, IsSuper = wasSuper, Via = via };
                            _Calls.Add( lastCall );
                        }
                    }
                }
                else if( first && f.Locals.TryGetValue( name, out string local ) )
                {
                    result = local;
                    access = null;
                }
                else
                {
                    var v = on == null ? null : FindVar( on, name );
                    // Slots[2].Holder.Health = 1 writes to Holder, not to Slots
                    if( v == null && type != null && _Structs.TryGetValue( type, out var members ) && members.TryGetValue( name, out var member ) ) result = member.Type;
                    if( v != null )
                    {
                        result = v.Type;
                        if( !isStatic )
                        {
                            access = new Access { In = f, Var = v, Token = i, IsRead = true, IsForeign = foreign, Via = via };
                            _Accesses.Add( access );
                            if( Find( v.Type ) != null ) before = access;
                        }
                    }
                    if( name == "remoterole" && !foreign && next + 1 < end && tokens[next].Is( "=" ) && !tokens[next + 1].Is( "role_none" ) )
                    {
                        // ForceNetRelevant() in UT3's Actor does this for its own purposes. Ignore it.
                        if( self.Name != "actor" ) _SetsRemoteRole.Add( self );
                    }
                }
                while( next < end && tokens[next].Is( "[" ) ) next = self.Close( next ) + 1;

                // Position.X = 1 writes to Position, but Other.Health = 1 does not write to Other
                if( access != null ) last = access;
                else if( !first && Find( type ) != null && !(name == "length" && last != null && last.Var.IsDynamicArray) || isCall ) last = null;

                if( next + 1 < end && tokens[next].Is( "." ) && tokens[next + 1].Kind == TokenKind.Word )
                {
                    if( isStatic && name != "default" && name != "static" && name != "class" && name != "const" ) isStatic = false;
                    type = result;
                    if( type != null && type.StartsWith( "class<" ) ) type = type.Substring( 6 ).TrimEnd( '>' );
                    first = false;
                    // Things.Length = 0, Things.Remove( 0, 1 )
                    string what = tokens[next + 1].Text;
                    if( last != null && last == access && last.Var.IsDynamicArray && (what == "remove" || what == "insert") ) last.IsWrite = true;
                    i = next + 1;
                    continue;
                }

                if( last != null )
                {
                    bool counts = start > f.From && (tokens[start - 1].Is( "++" ) || tokens[start - 1].Is( "--" ));
                    bool after = next < end && IsAssign( tokens[next] );
                    if( counts || after )
                    {
                        last.IsWrite = true;
                        last.IsMember = access == null;
                        // A plain assignment does not read the variable
                        last.IsRead = false;
                    }
                    else if( FillsOutParam( f, start, next ) ) last.IsWrite = true;
                }
                if( lastCall != null && start > f.From )
                {
                    var p = tokens[start - 1];
                    lastCall.UsesResult = p.Is( "=" ) || p.Is( "return" ) || p.Is( "(" ) || p.Is( "," ) || p.Kind == TokenKind.Symbol && !p.Is( ";" ) && !p.Is( "{" ) && !p.Is( "}" ) && !p.Is( ")" ) && !p.Is( ":" );
                }
                return;
            }
        }

        private ScriptClass SpawnedClass( ScriptFunction f, int args )
        {
            var tokens = f.Owner.Tokens;
            if( args + 2 >= tokens.Length ) return null;
            if( tokens[args + 1].Is( "class" ) && tokens[args + 2].Kind == TokenKind.Name ) return Find( tokens[args + 2].Text.Split( '.' ).Last() );
            return null;
        }

        /// <summary>Checks if the range is a complete argument for an out parameter.</summary>
        private bool FillsOutParam( ScriptFunction f, int start, int end )
        {
            var tokens = f.Owner.Tokens;
            if( start <= f.From || end >= f.To || !tokens[start - 1].Is( "(" ) && !tokens[start - 1].Is( "," ) || !tokens[end].Is( ")" ) && !tokens[end].Is( "," ) ) return false;
            int index = 0, i = start - 1;
            for( int depth = 0; i > f.From; --i )
            {
                if( tokens[i].Is( ")" ) ) ++depth;
                else if( tokens[i].Is( "(" ) && depth-- == 0 ) break;
                else if( tokens[i].Is( "," ) && depth == 0 ) ++index;
            }
            if( i <= f.From || tokens[i - 1].Kind != TokenKind.Word ) return false;
            string name = tokens[i - 1].Text;
            // We don't resolve the class here. Any function with this name in one of the parent classes will do
            var target = FindFunction( f.Owner, name );
            if( target != null ) return index < target.Params.Count && target.Params[index].IsOut;
            return false;
        }

        private readonly HashSet<ScriptFunction> _Forgotten = new HashSet<ScriptFunction>();

        #endregion

        #region Who runs what

        /// <summary>Single player ladder and menu background classes.</summary>
        private static bool IsOffline( ScriptClass c ) => c.Name.StartsWith( "ut2sp_" ) || c.Name.StartsWith( "intro_" );

        private static bool IsDebug( ScriptFunction f ) => f.Name.IndexOf( "debug", StringComparison.OrdinalIgnoreCase ) >= 0 || f.Name.Equals( "DrawRoute", StringComparison.OrdinalIgnoreCase );

        /// <summary>Only reachable on servers.</summary>
        private static bool IsServer( Sides side ) => side != Sides.Nowhere && (side & Sides.Client) == 0;

        /// <summary>Only reachable on clients.</summary>
        private static bool IsClient( Sides side ) => side != Sides.Nowhere && (side & Sides.Server) == 0;

        /// <summary>Clients that have a copy of this actor.</summary>
        // The owning client runs all functions on its own pawn, so only the other clients matter here
        private Sides Audience( ScriptClass c ) =>
            IsA( c, "playercontroller", "inventory", "weaponfire" ) ? Sides.Owner : IsMonster( c ) ? Sides.Others : Sides.Client;

        // The engine does not replicate state changes. Clients only enter a state if they call GotoState themselves
        private readonly Dictionary<string, List<(ScriptClass On, Sides Sides)>> _Entries = new Dictionary<string, List<(ScriptClass, Sides)>>();
        private bool _KnowsStates;

        private void FindStates()
        {
            var entries = new Dictionary<string, List<(ScriptClass, Sides)>>();
            void Add( string state, ScriptClass on, Sides sides )
            {
                if( !entries.TryGetValue( state, out var list ) ) entries[state] = list = new List<(ScriptClass, Sides)>();
                list.Add( (on, sides) );
            }
            foreach( var c in _Loaded )
            {
                foreach( string state in c.AutoStates ) Add( state, c, Sides.Both );
                if( c.Defaults.TryGetValue( "initialstate", out string first ) ) Add( first.Trim( '\'', '"' ).Split( '.' ).Last(), c, Sides.Both );
            }
            foreach( var call in _Calls )
            {
                if( call.Name != "gotostate" ) continue;
                var side = SideAt( call );
                if( (side & Sides.Client) == 0 ) continue;
                var tokens = call.In.Owner.Tokens;
                var name = tokens[Math.Min( call.Token + 2, tokens.Length - 1 )];
                // GotoState( NextState ) can go to any state. GotoState( '' ) and GotoState( , 'Label' ) don't enter a new one
                if( name.Kind == TokenKind.Symbol || name.Text == "" || name.Is( "none" ) || name.Is( "initialstate" ) ) continue;
                Add( name.Kind == TokenKind.Name ? name.Text : "*", call.On ?? call.In.Owner, side );
            }
            _Entries.Clear();
            foreach( var x in entries ) _Entries[x.Key] = x.Value;
            _KnowsStates = true;
        }

        /// <summary>Returns the sides that can be in this function's state.</summary>
        private Sides InState( ScriptFunction f )
        {
            if( f.State == null || !_KnowsStates || !IsNetworked( f.Owner ) || !_Whole.Contains( f.Owner ) || IsA( f.Owner, "playercontroller" ) ) return Sides.Both;
            var sides = Sides.Server;
            string state = f.State.ToLowerInvariant();
            foreach( var x in _Entries )
            {
                if( x.Key != "*" && x.Key != state && !IsStateBelow( x.Key, state, f.Owner ) ) continue;
                foreach( var (on, there) in x.Value ) if( Related( on, f.Owner ) ) sides |= there;
            }
            return sides;
        }

        private bool IsStateBelow( string state, string parent, ScriptClass c )
        {
            for( int i = 0; i < 8; ++i )
            {
                state = _Family[c].Concat( Chain( c ) ).Select( x => x.StateParents.TryGetValue( state, out string p ) ? p : null ).FirstOrDefault( p => p != null );
                if( state == null || state == parent ) return state != null;
            }
            return false;
        }

        private Sides SideAt( ScriptFunction f, int token ) => _Runs[f] & _Sides[f.Owner][token];
        // Weapon.Fire() can't run on a side where Weapon is always None
        private Sides SideAt( Access a ) => SideAt( a.In, a.Token ) & Through( a.Via );
        private Sides SideAt( Call c ) => SideAt( c.In, c.Token ) & Through( c.Via );
        private Sides Through( Access via ) => via == null ? Sides.Both : Through( via.Via ) & Possible( via.Var );
        private Sides ReadAt( Access a ) => SideAt( a ) & _Matters[a.In.Owner][a.Token];

        private readonly HashSet<ScriptClass> _Whole = new HashSet<ScriptClass>();
        private readonly Dictionary<ScriptVar, Sides> _Possible = new Dictionary<ScriptVar, Sides>();
        private readonly Dictionary<ScriptClass, Sides> _Exists = new Dictionary<ScriptClass, Sides>();
        private Dictionary<ScriptVar, Access[]> _Writes;
        private ILookup<ScriptFunction, Access> _AccessesIn;
        private ILookup<ScriptClass, (ScriptFunction In, ScriptClass Class, int Token, bool HasOwner)> _SpawnsOf;
        /// <summary>Returns the class and all of its subclasses.</summary>
        private ILookup<ScriptClass, ScriptClass> _Family;
        private HashSet<ScriptVar> _HasDefault;

        /// <summary>
        /// Starts with every line that isn't excluded by a Role or NetMode check, then determines which side can have a non-default value in
        /// each variable and which side has the actors. Repeats this without the lines that turned out to be unreachable.
        /// </summary>
        private void FindSides( ICollection<ScriptClass> report )
        {
            _Family = _Loaded.SelectMany( x => Chain( x ).Select( c => (c, x) ) ).ToLookup( p => p.c, p => p.x );
            _SpawnsOf = _Spawns.ToLookup( s => s.Class );
            _AccessesIn = _Accesses.ToLookup( a => a.In );
            _Writes = _Accesses.Where( a => a.IsWrite ).GroupBy( a => a.Var ).ToDictionary( g => g.Key, g => g.ToArray() );
            _HasDefault = new HashSet<ScriptVar>( _Loaded.SelectMany( c => c.Defaults.Where( d => !IsNothing( d.Value ) ).Select( d => FindVar( c, d.Key ) ) ).Where( v => v != null ) );
            foreach( var c in _Loaded )
            {
                if( !IsA( c, "actor" ) || IsServerOnly( c ) || IsPlaced( c ) || _Family[c].Any( IsNetworked ) ) continue;
                _Alone.Add( c );
                ReadSides( c, null );
            }
            FindWhoRunsWhat();
            NarrowDown();
            NarrowDown();
            FindLate();
            // Assume the missing replication statement is there, so clients can pass checks such as if( Effect != None )
            var missing = new List<Finding>();
            CheckVariables( report, missing );
            foreach( var f in missing )
            {
                if( f.Rule == "needs-replication" && f.Severity == Severity.Warning ) _Fixed.Add( f.Class.Vars[f.Class.Source.Substring( f.Pos, f.Length ).ToLowerInvariant()] );
            }
            if( _Fixed.Count > 0 ) NarrowDown();
        }

        private readonly HashSet<ScriptClass> _Alone = new HashSet<ScriptClass>(), _MadeByClients = new HashSet<ScriptClass>();
        private readonly HashSet<ScriptVar> _Fixed = new HashSet<ScriptVar>();

        private void NarrowDown()
        {
            var possible = _Loaded.Where( _Whole.Contains ).SelectMany( c => c.Vars.Values ).ToDictionary( v => v, GetPossible );
            var exists = _Whole.ToDictionary( c => c, GetExists );
            FindStates();
            foreach( var x in possible ) _Possible[x.Key] = x.Value;
            foreach( var x in exists ) _Exists[x.Key] = x.Value;
            // Skip the first pass because we haven't evaluated wrappers such as HasAuthority() yet
            if( _CallAt != null )
            {
                var made = _Whole.Where( IsMadeByClients ).ToList();
                _Alone.ExceptWith( _MadeByClients );
                _MadeByClients.Clear();
                _MadeByClients.UnionWith( made.Where( _Alone.Add ).ToList() );
            }
            _Answers.Clear();
            if( _CallAt == null )
            {
                _CallAt = new Dictionary<(ScriptClass, int), Call>();
                foreach( var call in _Calls ) _CallAt[(call.In.Owner, call.Token)] = call;
            }
            foreach( var c in _Loaded )
            {
                ReadSides( c, CanBeSet );
            }
            FindWhoRunsWhat();
        }

        private static bool IsNothing( string value ) => value == "false" || value == "none" || value == "\"\"" || value.Trim( '0', '.', '-', '+' ) == "";

        /// <summary>Returns the sides that can have a value other than 0, False or None in this variable.</summary>
        private Sides Possible( ScriptVar v ) => _Possible.TryGetValue( v, out var sides ) ? sides : Sides.Both;

        private readonly Dictionary<(ScriptFunction, string), Sides> _Locals = new Dictionary<(ScriptFunction, string), Sides>();

        /// <summary>G = DeathMatch(Level.Game) is always None on clients. PC = Level.GetLocalPlayerController() is always None on dedicated servers.</summary>
        private Sides PossibleLocal( ScriptFunction f, string name )
        {
            if( _Locals.TryGetValue( (f, name), out var known ) ) return known;
            var tokens = f.Owner.Tokens;
            var sides = f.Params.Any( p => p.Name == name ) ? Sides.Both : Sides.Nowhere;
            for( int i = f.From; i + 1 < f.To && sides != Sides.Both; ++i )
            {
                if( !tokens[i].Is( name ) || i > f.From && tokens[i - 1].Is( "." ) ) continue;
                // foreach and out parameters can also set it
                if( tokens[i - 1].Is( "," ) && (tokens[i + 1].Is( ")" ) || tokens[i + 1].Is( "," )) ) sides = Sides.Both;
                if( !tokens[i + 1].Is( "=" ) ) continue;
                int end = i + 2;
                while( end < f.To && !tokens[end].Is( ";" ) ) ++end;
                if( end == i + 3 && tokens[i + 2].Is( "none" ) ) continue;
                int game = tokens[end - 1].Is( ")" ) ? end - 2 : end - 1;
                if( tokens[game].Is( "game" ) && tokens[game - 1].Is( "." ) && (tokens[game - 2].Is( "level" ) || tokens[game - 2].Is( "worldinfo" )) ) sides |= Sides.Server;
                else if( end - 3 > i && tokens[end - 3].Is( "getlocalplayercontroller" ) ) sides |= Sides.Host | Sides.Client;
                else sides = Sides.Both;
            }
            return _Locals[(f, name)] = sides == Sides.Nowhere ? Sides.Both : sides;
        }

        private static readonly Access[] NoAccesses = new Access[0];

        private Sides GetPossible( ScriptVar v )
        {
            // Native code, the ini, the editor, or a class we don't have could also set it
            if( _Fixed.Contains( v ) || IsEngineVar( v ) || !_Whole.Contains( v.Owner ) || _HasDefault.Contains( v ) || v.Flags.Overlaps( SetElsewhere ) ) return Sides.Both;
            if( v.Flags.Contains( "editable" ) && !IsA( v.Owner, "inventory", "projectile", "weaponfire", "pawn", "controller" ) ) return Sides.Both;
            if( FindReplicated( v.Owner, v.Name.ToLowerInvariant() ) != null ) return Sides.Both;
            var sides = Sides.Nowhere;
            // Never set in script. Native classes might still set it in C++
            bool isCleared = !v.Owner.IsNative && !_Writes.ContainsKey( v );
            foreach( var a in _Writes.TryGetValue( v, out var writes ) ? writes : (IEnumerable<Access>)NoAccesses )
            {
                var tokens = a.In.Owner.Tokens;
                if( !a.IsRead && a.Token + 3 < tokens.Length && tokens[a.Token + 1].Is( "=" ) && tokens[a.Token + 3].Is( ";" ) && IsNothing( tokens[a.Token + 2].Text ) )
                {
                    isCleared = true;
                    continue;
                }
                isCleared = false;
                sides |= SideAt( a );
                if( sides == Sides.Both ) return sides;
            }
            // Only ever set to False or None, so code that checks for it never runs
            return sides == Sides.Nowhere && !isCleared ? Sides.Both : sides;
        }

        private static readonly string[] SetElsewhere = { "config", "globalconfig", "localized", "input", "native", "travel" };

        /// <summary>Non-replicated actors only exist on the side that spawned them.</summary>
        private Sides GetExists( ScriptClass c )
        {
            if( !IsA( c, "actor" ) || IsNetworked( c ) || IsPlaced( c ) || IsClientOnly( c ) || IsServerOnly( c ) ) return Sides.Both;
            var sides = Sides.Nowhere;
            foreach( var x in _Family[c] )
            {
                if( IsNetworked( x ) || Mentioned.Contains( x.Name ) ) return Sides.Both;
                foreach( var s in _SpawnsOf[x] ) sides |= SideAt( s.In, s.Token );
            }
            return sides == Sides.Nowhere ? Sides.Both : sides;
        }

        /// <summary>Only spawned by the owning client. The client has authority over it, so it can run all functions.</summary>
        private bool IsMadeByClients( ScriptClass c )
        {
            if( !IsA( c, "actor" ) || !IsNetworked( c ) || IsPlaced( c ) || IsA( c, "controller", "pawn", "inventory" ) ) return false;
            var sides = Sides.Nowhere;
            foreach( var x in _Family[c] )
            {
                if( Mentioned.Contains( x.Name ) ) return false;
                foreach( var s in _SpawnsOf[x] ) sides |= SideAt( s.In, s.Token );
            }
            return (sides & Sides.Client) != 0 && !sides.HasFlag( Sides.Dedicated );
        }

        private HashSet<string> _Mentioned;

        /// <summary>Classes that are referenced anywhere outside of Spawn( class'This' ).</summary>
        private HashSet<string> Mentioned
        {
            get
            {
                if( _Mentioned != null ) return _Mentioned;
                _Mentioned = new HashSet<string>();
                var spawned = new HashSet<(ScriptClass, int)>( _Spawns.Select( s => (s.In.Owner, s.Token + 3) ) );
                foreach( var c in _Loaded )
                {
                    for( int i = 0; i < c.Tokens.Length; ++i )
                    {
                        var t = c.Tokens[i];
                        bool isClass = t.Kind == TokenKind.Name && i > 0 && c.Tokens[i - 1].Is( "class" );
                        if( !isClass && t.Kind != TokenKind.Text || spawned.Contains( (c, i) ) ) continue;
                        // class'This'.default.Damage, and ForEach AllActors( class'This', X )
                        if( isClass && i + 1 < c.Tokens.Length && c.Tokens[i + 1].Is( "." ) || isClass && i > 2 && c.Tokens[i - 3].Text.EndsWith( "actors" ) ) continue;
                        _Mentioned.Add( t.Text.Trim( '"' ).ToLowerInvariant().Split( '.' ).Last() );
                    }
                    foreach( string value in c.Defaults.Values.Concat( c.ObjectDefaults ) )
                    {
                        foreach( string part in value.Split( '\'', '"', '(', ')', ',', '=' ) ) _Mentioned.Add( part.Split( '.' ).Last().Trim().ToLowerInvariant() );
                    }
                }
                return _Mentioned;
            }
        }

        private ILookup<string, ScriptFunction> _Named;
        private HashSet<string> _Called;
        private ILookup<ScriptFunction, Call> _CallsIn, _CallsOf;
        private readonly Dictionary<(string, ScriptClass), ScriptFunction[]> _Targets = new Dictionary<(string, ScriptClass), ScriptFunction[]>();
        private static readonly ScriptFunction[] NoFunctions = new ScriptFunction[0];

        /// <summary>Returns all functions a call might resolve to.</summary>
        private IEnumerable<ScriptFunction> TargetsOf( Call call )
        {
            // Called by the engine
            string name = call.Name == "settimer" ? "timer" : call.Name;
            if( call.IsSuper && call.Name != "settimer" ) return call.Target != null ? new[] { call.Target } : NoFunctions;
            if( call.On == null ) return _Named[name];
            if( _Targets.TryGetValue( (name, call.On), out var known ) ) return known;
            return _Targets[(name, call.On)] = _Named[name].Where( x => Related( x.Owner, call.On ) ).ToArray();
        }

        /// <summary>Returns true if we can't find any calls to this function.</summary>
        private static readonly string[] MadeByScript = { "projectile", "effects", "emitter", "xemitter", "projector", "weaponfire", "inventoryattachment", "damagetype" };
        private HashSet<string> _InUse;

        /// <summary>Returns true if nothing references this class, i.e. it's most likely unused.</summary>
        private bool IsUnused( ScriptClass c )
        {
            if( _InUse == null )
            {
                _InUse = new HashSet<string>();
                var byName = _Loaded.ToLookup( x => x.Name );
                var queue = new Queue<ScriptClass>( _Loaded.Where( x => !IsA( x, MadeByScript ) || !_Whole.Contains( x ) ) );
                var done = new HashSet<ScriptClass>( queue );
                while( queue.Count > 0 )
                {
                    var x = queue.Dequeue();
                    var words = x.Tokens.Where( t => t.Kind != TokenKind.Symbol && t.Kind != TokenKind.Number ).Select( t => t.Text )
                        .Concat( x.Defaults.Values ).Concat( x.ObjectDefaults ).SelectMany( w => w.Split( '.', '\'', '"', '(', ')', ',', '=', ' ' ) );
                    foreach( string word in words )
                    {
                        if( word == x.Name || !_InUse.Add( word ) ) continue;
                        // Only count references in classes that are used themselves. Parent classes count as used too
                        foreach( var used in byName[word].SelectMany( Chain ) ) if( done.Add( used ) ) queue.Enqueue( used );
                    }
                }
            }
            return IsA( c, MadeByScript ) && _Whole.Contains( c ) && !_Family[c].Any( x => _InUse.Contains( x.Name ) );
        }

        private bool IsUnused( ScriptFunction f ) =>
            !f.IsStateCode && !_Called.Contains( f.Name.ToLowerInvariant() ) && !f.Flags.Contains( "event" ) && !f.Flags.Contains( "exec" ) && !f.Flags.Contains( "delegate" ) && !IsEngineEvent( f );

        private void FindWhoRunsWhat()
        {
            if( _Named == null )
            {
                _Named = _Loaded.SelectMany( c => c.Functions ).Where( f => !f.IsStateCode ).ToLookup( f => f.Name.ToLowerInvariant() );
                // Super.Something() is not a call to Something
                _Called = new HashSet<string>( _Calls.Where( c => !c.IsSuper || !c.Name.Equals( c.In.Name, StringComparison.OrdinalIgnoreCase ) ).Select( c => c.Name ) );
                _CallsIn = _Calls.ToLookup( c => c.In );
                _CallsOf = _Calls.Where( c => c.Target != null ).ToLookup( c => c.Target );
            }
            var queue = new Queue<(ScriptFunction, ScriptClass)>();
            // Track the class each function runs in. If one weapon calls it on clients, that doesn't mean its sibling classes do
            var runsIn = new Dictionary<ScriptFunction, Dictionary<ScriptClass, Sides>>();

            void AddFor( ScriptFunction f, ScriptClass self, Sides sides )
            {
                sides &= CanRun( f );
                if( !runsIn.TryGetValue( f, out var known ) ) known = runsIn[f] = new Dictionary<ScriptClass, Sides>();
                // Give up and treat all of them as used
                if( self != f.Owner && (known.Count > 40 || IsA( f.Owner, self.Name )) ) self = f.Owner;
                known.TryGetValue( self, out var old );
                var covered = old;
                foreach( var x in known ) if( (sides & ~covered) != 0 && x.Key != self && IsA( self, x.Key.Name ) ) covered |= x.Value;
                if( (sides & ~covered) == 0 ) return;
                known[self] = old | sides;
                _Runs[f] |= sides;
                queue.Enqueue( (f, self) );
            }
            void Add( ScriptFunction f, Sides sides ) => AddFor( f, f.Owner, sides );

            foreach( var f in _Loaded.SelectMany( c => c.Functions ) )
            {
                _Runs[f] = Sides.Nowhere;
            }
            foreach( var f in _Loaded.SelectMany( c => c.Functions ) )
            {
                string name = f.Name.ToLowerInvariant();
                var direction = f.IsStateCode ? Direction.None : DirectionOf( f );
                if( IsClientOnly( f.Owner ) ) Add( f, Sides.Client );
                else if( IsServerOnly( f.Owner ) ) Add( f, Sides.Server );
                // The server runs the function locally if the actor has no owning client
                else if( direction == Direction.ToClient ) Add( f, MayHaveOwner( f.Owner ) ? Sides.Owner : Sides.Server );
                else if( direction == Direction.ToServer ) Add( f, Sides.Server );
                else if( ClientEvents.Contains( name ) ) Add( f, Sides.Client );
                else if( ServerEvents.Contains( name ) ) Add( f, Sides.Server );
                // The server executes admin commands and cheats, even though they are typed on the client
                else if( f.Flags.Contains( "exec" ) ) Add( f, IsA( f.Owner, "adminbase", "cheatmanager" ) ? Sides.Server : Sides.Owner );
                // Timers only run on clients if a simulated function starts them
                else if( name == "timer" && !f.IsStateCode ) Add( f, Sides.Server );
                else if( f.IsStateCode || f.Flags.Contains( "event" ) || !_Called.Contains( name ) || HudAsks.Contains( name ) || IsEngineEvent( f ) )
                {
                    // The engine only calls simulated events on clients
                    Add( f, Sides.Both );
                }
            }

            while( queue.Count > 0 )
            {
                var (f, self) = queue.Dequeue();
                foreach( var call in _CallsIn[f] )
                {
                    var side = runsIn[f][self] & _Sides[f.Owner][call.Token] & Through( call.Via );
                    if( side == Sides.Nowhere ) continue;
                    var on = call.IsForeign ? call.On : self;
                    foreach( var target in TargetsOf( call ) )
                    {
                        if( !call.IsForeign && !call.IsSuper && !Related( target.Owner, self ) ) continue;
                        var direction = call.IsSuper ? Direction.None : DirectionOf( target );
                        var there = side;
                        if( direction == Direction.ToServer && (side & Sides.Client) != 0 ) there = Sides.Server;
                        else if( direction == Direction.ToClient && (side & Sides.Server) != 0 && MayHaveOwner( target.Owner ) ) there = Sides.Owner;
                        // The pawn isn't an autonomous proxy yet at this point, so clients skip non-simulated functions
                        if( BeforeOwned.Contains( f.Name.ToLowerInvariant() ) && !target.IsSimulated && IsA( target.Owner, "pawn" ) ) there &= Sides.Server;
                        AddFor( target, on != null && IsA( on, target.Owner.Name ) ? on : target.Owner, there );
                    }
                }
            }
        }

        private static readonly HashSet<string> BeforeOwned = new HashSet<string> { "prebeginplay", "beginplay", "postbeginplay", "setinitialstate" };

        private readonly HashSet<ScriptFunction> _Late = new HashSet<ScriptFunction>();

        /// <summary>Functions that get called during the match, instead of just at level startup or right after spawning the actor.</summary>
        private void FindLate()
        {
            var early = new HashSet<ScriptFunction>();
            var queue = new Queue<ScriptFunction>();
            var late = new Queue<ScriptFunction>();
            foreach( var f in _Loaded.SelectMany( c => c.Functions ) )
            {
                string name = f.Name.ToLowerInvariant();
                if( !f.IsStateCode && name != "reset" && StartEvents.Contains( name ) && early.Add( f ) ) queue.Enqueue( f );
                else if( (f.IsStateCode || !_Called.Contains( name ) || IsEngineEvent( f ) || f.Flags.Contains( "exec" )) && _Late.Add( f ) ) late.Enqueue( f );
            }
            while( queue.Count > 0 )
            {
                var f = queue.Dequeue();
                foreach( var call in _CallsIn[f] )
                {
                    foreach( var target in TargetsOf( call ) )
                    {
                        // Projectiles that notify the GRI do this when they are fired
                        if( call.Name == "settimer" || call.IsForeign && !IsFromTheStart( f.Owner ) && !IsNew( f, call.Token ) )
                        {
                            if( _Late.Add( target ) ) late.Enqueue( target );
                        }
                        else if( early.Add( target ) ) queue.Enqueue( target );
                    }
                }
            }
            while( late.Count > 0 )
            {
                foreach( var call in _CallsIn[late.Dequeue()] )
                {
                    // Mine = Spawn( class'NCMine' ); Mine.Setup();
                    if( call.IsForeign && IsNew( call.In, call.Token ) ) continue;
                    foreach( var target in TargetsOf( call ) ) if( _Late.Add( target ) ) late.Enqueue( target );
                }
            }
        }

        private bool IsFromTheStart( ScriptClass c ) => IsA( c, "gameinfo", "mutator", "gamerules", "gamereplicationinfo", "levelinfo" );

        /// <summary>Checks if the actor before the dot was spawned in the same function.</summary>
        private static bool IsNew( ScriptFunction f, int token )
        {
            var tokens = f.Owner.Tokens;
            if( token - 2 < f.From || !tokens[token - 1].Is( "." ) || tokens[token - 2].Kind != TokenKind.Word ) return false;
            string name = tokens[token - 2].Text;
            for( int i = token - 3; i > f.From; --i )
            {
                if( !tokens[i].Is( name ) || !tokens[i + 1].Is( "=" ) ) continue;
                for( ; !tokens[i].Is( ";" ) && i < token; ++i ) if( tokens[i].Is( "spawn" ) ) return true;
                return false;
            }
            return false;
        }

        private bool IsLate( Access a ) => a.IsForeign ? !IsNew( a.In, a.Token ) && (_Late.Contains( a.In ) || !IsFromTheStart( a.In.Owner )) : _Late.Contains( a.In );

        private readonly Dictionary<ScriptFunction, bool> _Events = new Dictionary<ScriptFunction, bool>();

        private bool IsEngineEvent( ScriptFunction f )
        {
            if( _Events.TryGetValue( f, out bool known ) ) return known;
            ScriptFunction root = null;
            foreach( var c in Chain( f.Owner ) ) root = FindFunction( c, f.Name ) ?? root;
            return _Events[f] = root != null && root.Flags.Contains( "event" );
        }

        private bool Related( ScriptClass a, ScriptClass b ) => IsA( a, b.Name ) || IsA( b, a.Name );

        /// <summary>PostRender2D is not in this list because it runs for every visible pawn.</summary>
        private static readonly HashSet<string> OwnScreen = new HashSet<string> { "drawhud", "displaydebug", "renderoverlays", "drawcrosshair", "specialdrawcrosshair", "drawweaponinfo" };

        private Sides CanRun( ScriptFunction f )
        {
            var all = Sides.Server | Audience( f.Owner );
            if( IsClientOnly( f.Owner ) ) return f.IsStatic ? Sides.Both : Sides.Client;
            if( IsServerOnly( f.Owner ) ) return f.IsStatic ? Sides.Both : Sides.Server;
            if( !f.IsStatic && _Exists.TryGetValue( f.Owner, out var exists ) ) all &= exists;
            // Corpses are torn off, so every client has authority over its own copy
            if( IsA( f.Owner, "pawn" ) && !IsA( f.Owner, "vehicle" ) && IsDying( f ) ) return Sides.Server | Sides.Client;
            all &= InState( f );
            // On clients, the engine only calls Timer() for autonomous proxies and torn off actors
            if( f.Name.Equals( "timer", StringComparison.OrdinalIgnoreCase ) && IsA( f.Owner, "pawn" ) && !IsA( f.Owner, "vehicle" ) && !IsDying( f ) ) all &= ~Sides.Others;
            // State code only runs on clients if the state is simulated, even for autonomous proxies (AActor::ProcessState)
            if( f.IsStateCode && IsNetworked( f.Owner ) && !f.IsSimulated ) return Sides.Server;
            if( f.IsStatic ) return Sides.Both;
            // Rendering always happens locally
            if( (IsA( f.Owner, "inventory" ) || IsA( f.Owner, "pawn" ) && OwnScreen.Contains( f.Name.ToLowerInvariant() )) && f.Params.Any( p => p.Type == "canvas" ) ) all &= Sides.Host | Sides.Owner;
            if( !IsNetworked( f.Owner ) || _Alone.Contains( f.Owner ) || f.IsSimulated || f.IsNative ) return all;
            // Other clients only have a simulated proxy of this pawn, so they skip it
            if( IsAutonomous( f.Owner ) || DirectionOf( f ) == Direction.ToClient ) return all & (Sides.Server | Sides.Owner);
            return all & Sides.Server;
        }

        #endregion

        #region Checks

        private Finding Report( List<Finding> findings, string rule, Severity severity, ScriptClass c, int pos, int length, string message, string fix )
        {
            var f = new Finding { Rule = rule, Severity = severity, Class = c, Pos = pos, Length = length, Message = message, Fix = fix };
            findings.Add( f );
            return f;
        }

        private static string Display( ScriptClass c ) => c.Source.Substring( c.NamePos, c.Name.Length );

        private void CheckReplicationBlock( ScriptClass c, List<Finding> findings )
        {
            foreach( var pair in c.Replicated )
            {
                var r = pair.Value;
                c.Vars.TryGetValue( pair.Key, out var v );
                if( v != null && v.IsDynamicArray )
                {
                    Report( findings, "dynamic-array", Severity.Error, c, r.Pos, r.Name.Length,
                        $"{r.Name} is a dynamic array, the engine never sends those. It stays empty on clients.",
                        $"Use a fixed size array like {r.Name}[16], or send the entries one by one with a replicated function." );
                }
                else if( v != null && r.Direction == Direction.ToServer )
                {
                    Report( findings, "wrong-way", Severity.Error, c, r.Pos, r.Name.Length,
                        $"{r.Name} is a variable under Role < ROLE_Authority. Variables only go from the server to clients, so it's never sent.",
                        $"Send it to the server with a function in that block, like ServerSet{r.Name}(). If only the player's own game uses it, take it out of the block." );
                }

                var f = v == null ? c.Functions.FirstOrDefault( x => !x.IsStateCode && x.State == null && x.Name.Equals( r.Name, StringComparison.OrdinalIgnoreCase ) ) : null;
                if( f != null && r.Direction == Direction.ToServer && !IsA( c, Owned ) && IsA( c, "actor" ) && !HasOwner( c ) )
                {
                    Report( findings, "no-owner", Severity.Warning, c, r.Pos, r.Name.Length,
                        $"{r.Name} only gets to the server if the player owns this actor, and nothing here gives a {Display( c )} an owner. The server drops the call.",
                        "Spawn it with the PlayerController as its owner or call SetOwner(), or put the function in the PlayerController or its LinkedReplicationInfo." );
                }
            }

            if( c.Replicated.Count > 0 && IsA( c, "actor" ) && !IsClientOnly( c ) && !IsNetworked( c ) && !_Loaded.Any( x => x != c && IsA( x, c.Name ) && IsNetworked( x ) )
                // Function calls on actors owned by a player open a channel if necessary
                && (c.Replicated.Keys.Any( c.Vars.ContainsKey ) || !IsA( c, Owned ) && !HasOwner( c ))
                && !(IsUE3 && IsPlaced( c )) )
            {
                var r = c.Replicated.Values.First();
                Report( findings, "never-sent", IsUE3 ? Severity.Hint : Severity.Warning, c, r.Pos, r.Name.Length,
                    $"{Display( c )} has a replication block, but its RemoteRole is ROLE_None. Clients never get this actor, so nothing in the block is sent.",
                    "Set RemoteRole=ROLE_SimulatedProxy in defaultproperties, and bAlwaysRelevant=True if everybody has to have it. That sends the position once, an actor that script keeps moving needs ROLE_DumbProxy or bUpdateSimulatedPosition=True. If every player's game spawns its own, the block can go." );
            }
        }

        private static bool IsDying( ScriptFunction f ) =>
            f.State != null && f.State.IndexOf( "dying", StringComparison.OrdinalIgnoreCase ) >= 0 || f.Name.StartsWith( "PlayDying", StringComparison.OrdinalIgnoreCase )
            || OnBodies.Contains( f.Name.ToLowerInvariant() );
        private static readonly HashSet<string> OnBodies = new HashSet<string> { "tornoff", "kimpact", "kskelconvulse" };

        private readonly Dictionary<ScriptClass, bool> _MayHaveOwner = new Dictionary<ScriptClass, bool>();

        /// <summary>Checks if a player can own this actor. Replicated functions need an owning connection.</summary>
        private bool MayHaveOwner( ScriptClass c )
        {
            if( _MayHaveOwner.TryGetValue( c, out bool known ) ) return known;
            return _MayHaveOwner[c] = IsA( c, Owned ) || !IsA( c, "actor" ) || !_Whole.Contains( c ) || HasOwner( c );
        }

        private bool HasOwner( ScriptClass c ) =>
            _SetsOwner.Any( x => Related( x, c ) ) || _Spawns.Any( s => s.HasOwner && Related( s.Class, c ) );

        private void CheckSimulated( ScriptClass c, List<Finding> findings )
        {
            if( !IsNetworked( c ) || IsAutonomous( c ) || IsOffline( c ) ) return;
            foreach( var f in c.Functions )
            {
                if( f.IsStateCode || f.IsSimulated || f.IsNative || f.IsStatic || f.IsEmpty || f.Flags.Contains( "delegate" ) || DirectionOf( f ) != Direction.None ) continue;
                if( f.Flags.Contains( "exec" ) && IsA( c, "inventory" ) )
                {
                    if( Uses( f, "nm_standalone" ) || IsForOffline( f ) ) continue;
                    // The compiler only accepts functions declared in this class, outside of states
                    bool isNew = c.Functions.Any( x => x.State == null && x.Name == f.Name ) && FindFunction( ParentOf( c ), f.Name ) == null;
                    var exec = Report( findings, "exec-does-nothing", Severity.Hint, c, f.Pos, f.Name.Length,
                        $"{f.Name} is an exec function in an actor that clients only have a copy of, and it isn't simulated or replicated. Typing or binding it does nothing online.",
                        isNew && IsUnreal3 ? $"Call a reliable server function from it. Or make it simulated if the client should run it."
                        : isNew ? $"replication {{ reliable if (Role < ROLE_Authority) {f.Name}; }} sends it to the server. Or make it simulated if the client should run it."
                            : "Make it simulated if the client should run it. If it's for the server, call a new replicated function from it." );
                    exec.CanReplicate = isNew && !IsUnreal3;
                    continue;
                }
                // The engine does not replicate state changes, so clients stay in their current state
                if( (InState( f ) & Sides.Client) == 0 || IsA( c, "pawn" ) && IsDying( f ) ) continue;
                var parent = FindFunction( ParentOf( c ), f.Name, f.State );
                if( parent == null || !parent.IsSimulated || parent.IsEmpty ) continue;
                if( (_Runs[parent] & Sides.Client) == 0 || NotForClients.Contains( f.Name.ToLowerInvariant() ) ) continue;
                // This is server-only on purpose if the actor destroys itself on clients or if the server replicates the explosion
                if( !DoesSomething( f ) || c.NamesUsed.Contains( "btearoff" ) || _Spawns.Any( s => s.In == f && IsNetworked( s.Class ) ) ) continue;
                // We don't care if clients skip the damage code because the server handles it. We do care about effects and sounds.
                bool shows = (IsVisible( f, c ) || IsVisible( parent, c )) && !IsUnused( c );
                if( !shows && !_AccessesIn[parent].Any( a => a.IsWrite && (_Sides[parent.Owner][a.Token] & Sides.Client) != 0 ) ) continue;
                // Ignore timers that never get started
                var starter = f.Name.Equals( "timer", StringComparison.OrdinalIgnoreCase )
                    ? c.Functions.FirstOrDefault( x => !x.IsStateCode && !x.IsSimulated && StartEvents.Contains( x.Name.ToLowerInvariant() ) && Uses( x, "settimer" ) ) : null;
                Report( findings, "lost-simulated", shows ? Severity.Warning : Severity.Hint, c, f.Pos, f.Name.Length,
                    $"{f.Name} is simulated in {Display( parent.Owner )} but not here, so clients run neither version of it.",
                    "Put simulated in front of it"
                    + (starter != null ? $", and in front of {starter.Name}, which starts it" : "") + ". "
                    + "Look at the values it uses first, clients only have what was sent to them. "
                    + (Uses( f, "game" ) ? "Keep what uses Level.Game behind Role == ROLE_Authority, clients don't have that." : "If only the server should run it, check Role == ROLE_Authority inside.") );
            }
        }

        private static readonly HashSet<string> Visible = new HashSet<string>
        {
            "spawn", "playanim", "loopanim", "tweenanim", "playownedsound", "setdrawscale", "setdrawscale3d", "setstaticmesh", "linkmesh", "skins",
            "bhidden", "attachtobone", "setbonescale", "setbonerotation", "overlaymaterial", "setoverlaymaterial", "kill", "lighttype", "bdynamiclight", "settimer"
        };

        // The server handles damage, ammo and round resets
        private static readonly HashSet<string> NotForClients = new HashSet<string> { "reset", "consumeammo", "displaydebug", "hurtradius", "targetedhurtradius", "takedamage" };

        private bool IsVisible( ScriptFunction f, ScriptClass c )
        {
            for( int i = f.From; i < f.To; ++i )
            {
                if( !Visible.Contains( f.Owner.Tokens[i].Text ) || (_Sides[f.Owner][i] & Sides.Client) == 0 ) continue;
                if( !f.Owner.Tokens[i].Is( "settimer" ) ) return true;
                // Skip timers that only matter to the server
                var timer = FindFunction( c, "timer", f.State );
                if( timer != null && !timer.IsEmpty && (timer.IsSimulated || FindFunction( ParentOf( timer.Owner ), "timer", f.State ) is { IsSimulated: true, IsEmpty: false }) ) return true;
            }
            return false;
        }

        private static bool Uses( ScriptFunction f, string word )
        {
            for( int i = f.From; i < f.To; ++i ) if( f.Owner.Tokens[i].Is( word ) ) return true;
            return false;
        }

        /// <summary>Checks for debug commands that return immediately in online games.</summary>
        private bool IsForOffline( ScriptFunction f )
        {
            var c = f.Owner;
            bool any = false;
            for( int i = f.From; i < f.To; ++i )
            {
                if( c.Tokens[i].Is( "if" ) && i + 1 < f.To && c.Tokens[i + 1].Is( "(" ) ) i = c.Close( i + 1 );
                else if( IsAssign( c.Tokens[i] ) || c.Tokens[i].Is( "(" ) )
                {
                    if( _Sides[c][i] != Sides.Nowhere ) return false;
                    any = true;
                }
            }
            return any;
        }

        /// <summary>Checks if the function would call or change anything on clients if it were simulated.</summary>
        private bool DoesSomething( ScriptFunction f )
        {
            var tokens = f.Owner.Tokens;
            for( int i = f.From; i < f.To; ++i )
            {
                if( (_Sides[f.Owner][i] & Sides.Client) == 0 || tokens[i].Is( "if" ) ) continue;
                if( IsAssign( tokens[i] ) || i > f.From && tokens[i].Is( "(" ) && tokens[i - 1].Kind == TokenKind.Word && !tokens[i - 1].Is( "if" ) && !tokens[i - 1].Is( "return" ) ) return true;
            }
            return false;
        }

        // Camera and canvas functions. Listen servers only run these for the local player
        private static bool IsView( ScriptFunction f ) =>
            ViewWords.Any( w => f.Name.IndexOf( w, StringComparison.OrdinalIgnoreCase ) >= 0 );
        private static readonly string[] ViewWords = { "camera", "calcview", "calcbehindview", "calcfirstperson", "render", "draw", "hud", "canvas" };

        /// <summary>Returns the reason why we can't add this to the replication block.</summary>
        private string AlsoNeeds( ScriptClass c, bool isLate )
        {
            if( Chain( c ).SelectMany( x => x.Functions ).Any( SwitchesOff ) ) return $" That's not enough by itself, {Display( c )} sets its own RemoteRole to ROLE_None.";
            return isLate && Default( c, "bnettemporary" ) == "true" ? $" {Display( c )} also needs bNetTemporary=False, or clients only get what it was at the start." : "";
        }

        private static bool SwitchesOff( ScriptFunction f )
        {
            var t = f.Owner.Tokens;
            for( int i = f.From; i + 2 < f.To; ++i )
            {
                if( t[i].Is( "remoterole" ) && t[i + 1].Is( "=" ) && t[i + 2].Is( "role_none" ) && (i == 0 || !t[i - 1].Is( "." )) ) return true;
            }
            return false;
        }

        /// <summary>Checks if clients were probably meant to set this themselves.</summary>
        private string LostSimulated( ScriptFunction f, bool canSend = true )
        {
            if( f.IsStateCode || f.IsSimulated || f.IsStatic || DirectionOf( f ) != Direction.None || !IsNetworked( f.Owner ) || IsAutonomous( f.Owner ) ) return null;
            var parent = FindFunction( ParentOf( f.Owner ), f.Name, f.State );
            if( parent != null && parent.IsSimulated && !parent.IsEmpty && parent.Owner.Name != "actor" )
            {
                return $"{f.Name} is simulated in {Display( parent.Owner )} but not in {Display( f.Owner )}. With simulated in front of it clients set this themselves{(canSend ? ", or send it with a replication block" : "")}.";
            }
            string name = f.Name.ToLowerInvariant();
            return name != "reset" && StartEvents.Contains( name )
                ? $"Put simulated in front of {f.Name} in {Display( f.Owner )} and clients set this themselves.{(canSend ? " If only the server can know the value, send it with a replication block." : "")}" : null;
        }

        /// <summary>Checks for copies of replicated variables, e.g. AccuracyScale = WRep.AccuracyScale.</summary>
        private bool IsFromServer( Access a )
        {
            var tokens = a.In.Owner.Tokens;
            int i = a.Token + 1;
            while( i < a.In.To && !tokens[i].Is( "=" ) && !tokens[i].Is( ";" ) ) ++i;
            for( ; i < a.In.To && !tokens[i].Is( ";" ); ++i )
            {
                if( tokens[i].Kind == TokenKind.Word && !tokens[i - 1].Is( "." ) && FindReplicated( a.In.Owner, tokens[i].Text ) is { } r && r.Direction == Direction.ToClient && FindVar( a.In.Owner, tokens[i].Text ) != null ) return true;
            }
            return false;
        }

        /// <summary>Checks for harmless cleanup code, e.g. if( Trail != None ) Trail.Destroy();</summary>
        private static bool IsCleanup( Access a )
        {
            var t = a.In.Owner.Tokens;
            string name = a.Var.Name.ToLowerInvariant();
            int i = a.Token + 1;
            if( i + 4 < t.Length && t[i].Is( "!=" ) && t[i + 1].Is( "none" ) && t[i + 2].Is( ")" ) )
            {
                i += t[i + 3].Is( "{" ) ? 4 : 3;
                if( i >= t.Length || !t[i].Is( name ) ) return false;
                ++i;
            }
            return i + 1 < t.Length && t[i].Is( "." ) && (t[i + 1].Is( "destroy" ) || t[i + 1].Is( "kill" ) || t[i + 1].Is( "btearoff" ));
        }

        /// <summary>Checks if the client sends this setting to the server.</summary>
        private bool IsSetting( ScriptVar v ) =>
            (v.Flags.Contains( "config" ) || v.Flags.Contains( "globalconfig" )) && _Writes.TryGetValue( v, out var writes ) && writes.Any( a => !a.In.IsStateCode && DirectionOf( a.In ) == Direction.ToServer );

        /// <summary>Checks for flags that get set and reset within a single call. These don't need replication.</summary>
        private bool IsSwitch( ScriptVar v )
        {
            if( v.Type != "bool" || !_Writes.TryGetValue( v, out var writes ) ) return false;
            foreach( var g in writes.GroupBy( a => a.In ) )
            {
                var tokens = g.Key.Owner.Tokens;
                int first = g.Min( a => a.Token ), last = g.Max( a => a.Token );
                if( first == last || !tokens[first + 2].Is( "true" ) || !tokens[last + 2].Is( "false" ) ) return false;
                // if( X ) bOn = true; else bOn = false; does not count
                for( int i = first, depth = 0; i < last; ++i )
                {
                    if( tokens[i].Is( "{" ) ) ++depth;
                    if( tokens[i].Is( "}" ) && --depth < 0 || depth == 0 && tokens[i].Is( "else" ) ) return false;
                }
            }
            return true;
        }

        /// <summary>Lists every line that uses a variable or calls a function, and the sides that can reach it. Used by --explain.</summary>
        public IEnumerable<string> Explain( string className, string name )
        {
            string Who( Sides s ) => s == Sides.Nowhere ? "nobody" : s == Sides.Both ? "everybody" : string.Join( ", ", new[]
            {
                (Sides.Dedicated, "dedicated server"), (Sides.Host, "player who hosts"), (Sides.Owner, "client of the player who owns it"), (Sides.Others, "other clients")
            }.Where( x => (s & x.Item1) != 0 ).Select( x => x.Item2 ) );
            string Line( ScriptFunction f, int token ) => $"{f.Owner.Path}({f.Owner.LineOf( f.Owner.Tokens[token].Pos )}): {f.Title}";
            bool Fits( ScriptClass c, string n ) => c.Name.Equals( className, StringComparison.OrdinalIgnoreCase ) && n.Equals( name, StringComparison.OrdinalIgnoreCase );

            foreach( var v in _Loaded.SelectMany( c => c.Vars.Values ).Where( v => Fits( v.Owner, v.Name ) ) )
            {
                var sent = FindReplicated( v.Owner, v.Name.ToLowerInvariant() );
                yield return $"{v.Name}: {(sent == null ? "isn't sent" : sent.Direction == Direction.ToClient ? "sent to clients" : "sent to the server")}, can have something in it on: {Who( Possible( v ) )}";
                foreach( var a in _Accesses.Where( a => a.Var == v ) )
                {
                    yield return $"  {Line( a.In, a.Token )} {(a.IsWrite ? a.IsRead ? "changes" : "sets" : "reads")} it on: {Who( a.IsWrite ? SideAt( a ) : ReadAt( a ) )}{(a.IsWrite && !IsLate( a ) ? " (at the start)" : "")}";
                }
            }
            foreach( var f in _Loaded.SelectMany( c => c.Functions ).Where( f => Fits( f.Owner, f.Name ) ) )
            {
                yield return $"{f.Title}: runs on {Who( _Runs.TryGetValue( f, out var runs ) ? runs : CanRun( f ) )}, replicated: {DirectionOf( f )}";
                foreach( var call in _CallsOf[f] ) yield return $"  {Line( call.In, call.Token )} calls it on: {Who( SideAt( call ) )}";
            }
        }

        private void CheckVariables( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var group in _Accesses.GroupBy( a => a.Var ) )
            {
                var v = group.Key;
                if( !report.Contains( v.Owner ) ) continue;
                if( IsSwitch( v ) || IsSetting( v ) || IsEngineVar( v ) || !IsNetworked( v.Owner ) || v.Flags.Contains( "native" ) || v.Flags.Contains( "localized" ) || v.Flags.Contains( "input" ) ) continue;
                // The variable refers to something that only exists on the server, so replicating it wouldn't help
                if( Find( v.Type ) is { } type && _Exists.TryGetValue( type, out var exists ) && (exists & Sides.Client) == 0 ) continue;
                string name = v.Name.ToLowerInvariant();
                var replicated = FindReplicated( v.Owner, name );

                Access serverWrite = null, clientWrite = null, serverRead = null, laterWrite = null, clientLater = null;
                Sides readers = Sides.Nowhere, writers = Sides.Nowhere;
                bool comesAlong = false;
                foreach( var a in group )
                {
                    var side = SideAt( a );
                    if( side == Sides.Nowhere ) continue;
                    if( a.IsWrite )
                    {
                        if( (side & Sides.Server) != 0 ) serverWrite = serverWrite ?? a;
                        if( (side & Sides.Client) != 0 ) clientWrite = clientWrite ?? a;
                        if( (side & Sides.Client) != 0 && IsFromServer( a ) ) comesAlong = true;
                        writers |= side & Sides.Client;
                        // Both sides often initialize the variable. Only look at the code that changes it later on
                        if( !IsLate( a ) ) continue;
                        if( IsServer( side ) ) laterWrite = laterWrite ?? a;
                        if( (side & Sides.Client) != 0 ) clientLater = clientLater ?? a;
                    }
                    if( a.IsRead && !IsCleanup( a ) )
                    {
                        side = ReadAt( a );
                        if( side.HasFlag( Sides.Dedicated ) && !IsView( a.In ) ) serverRead = serverRead ?? a;
                        readers |= side & Sides.Client;
                    }
                }

                // The server replicates it as part of another variable and the client unpacks it
                if( comesAlong ) continue;

                bool onlyAtStart = clientWrite != null && clientLater == null && laterWrite != null;
                if( onlyAtStart ) serverWrite = laterWrite;
                // Clients that read the variable but never set it
                var missing = readers & ~(onlyAtStart ? Sides.Nowhere : writers) & Audience( v.Owner );
                // Only pawns and weapons can differ per client. Menus always read the ReplicationInfo of the local player
                bool forOthers = !onlyAtStart && writers != Sides.Nowhere;
                if( forOthers && !IsA( v.Owner, "pawn", "inventoryattachment" ) ) missing = Sides.Nowhere;
                var clientRead = group.Where( x => x.IsRead && !IsCleanup( x ) && (ReadAt( x ) & missing) != 0 && (!forOthers || !x.IsForeign) )
                    .OrderBy( x => ReadAt( x ).HasFlag( Sides.Dedicated ) || IsUnused( x.In ) ).FirstOrDefault();
                if( serverWrite != null && clientRead != null && replicated == null )
                {
                    // Native code might set it on both sides
                    var sure = !onlyAtStart && !v.Owner.IsNative && !IsUnused( v.Owner ) && !ReadAt( clientRead ).HasFlag( Sides.Dedicated ) && !IsDebug( clientRead.In ) && !IsUnused( clientRead.In ) && !IsOffline( clientRead.In.Owner );
                    string who = forOthers ? "the clients of the other players" : "clients";
                    string see = onlyAtStart ? "Online players only see what it was at the start"
                        : forOthers ? "The other players only see its default value" : "Online players only see its default value";
                    var f = Report( findings, "needs-replication", sure ? Severity.Warning : Severity.Hint, v.Owner, v.Pos, v.Name.Length,
                        $"{v.Name} is set on the server ({Place( serverWrite )}) and used on {who} ({Place( clientRead )}), but it's never sent. {see}.",
                        LostSimulated( serverWrite.In, !v.IsDynamicArray )
                            ?? (v.IsDynamicArray ? "Dynamic arrays can't be replicated. Use a fixed size array, or send the entries with a replicated function."
                            : $"replication {{ {(IsUnreal3 ? "" : "reliable ")}if (bNetDirty && Role == ROLE_Authority) {v.Name}; }}" + AlsoNeeds( v.Owner, IsLate( serverWrite ) )) );
                    f.CanReplicate = !v.IsDynamicArray;
                    f.Related.Add( (serverWrite.In.Owner, Pos( serverWrite ), "The server sets it here") );
                    f.Related.Add( (clientRead.In.Owner, Pos( clientRead ), "Clients use it here") );
                }
                else if( clientWrite != null && serverWrite == null && serverRead != null && replicated == null
                    && IsA( v.Owner, "playercontroller", "pawn", "inventory" ) && !v.Flags.Contains( "config" ) && !v.Flags.Contains( "globalconfig" )
                    && Find( v.Type ) == null && !IsView( clientWrite.In ) && !_CallsIn[clientWrite.In].Any( x => x.Target != null && DirectionOf( x.Target ) == Direction.ToServer ) )
                {
                    var sure = IsServer( ReadAt( serverRead ) );
                    var f = Report( findings, "needs-server-function", sure ? Severity.Warning : Severity.Hint, v.Owner, v.Pos, v.Name.Length,
                        $"{v.Name} is only set on the player's own game ({Place( clientWrite )}), but the server uses it too ({Place( serverRead )}). The server never hears about the change.",
                        IsUnreal3 ? $"Send it with a function: reliable server function ServerSet{v.Name}(...)" : $"Send it with a function: reliable if (Role < ROLE_Authority) ServerSet{v.Name};" );
                    f.Related.Add( (clientWrite.In.Owner, Pos( clientWrite ), "The client sets it here") );
                    f.Related.Add( (serverRead.In.Owner, Pos( serverRead ), "The server uses it here") );
                }
            }
        }

        /// <summary>Checks if the function is empty in this class and all subclasses.</summary>
        private bool IsStub( ScriptFunction f ) =>
            f.IsEmpty && !_Family[f.Owner].Any( c => c != f.Owner && c.Functions.Any( x => !x.IsEmpty && x.Name.Equals( f.Name, StringComparison.OrdinalIgnoreCase ) ) );

        /// <summary>State functions are resolved at runtime, so any of those could be the target.</summary>
        private bool HasStateVersion( Call call, Sides side ) =>
            _Named[call.Name].Any( x => x.State != null && Related( x.Owner, call.On ?? call.In.Owner ) && (CanRun( x ) & side) != 0 );

        /// <summary>Actor.TakeDamage doesn't run on clients, but Pawn.TakeDamage does.</summary>
        private bool HasClientVersion( ScriptFunction f ) =>
            _Family[f.Owner].Any( c => c != f.Owner && FindFunction( c, f.Name ) is { } x && x.Owner == c && (CanRun( x ) & Sides.Client) != 0 );

        /// <summary>Checks if the client might have spawned this actor itself. In that case, it can run all functions.</summary>
        private bool ClientsMake( ScriptClass c ) => c != null && c.Name != "actor" && _Family[c].Append( c ).Any( x => _SpawnsOf[x].Any( s => (SideAt( s.In, s.Token ) & Sides.Client) != 0 ) );

        private static int Pos( Access a ) => a.In.Owner.Tokens[a.Token].Pos;
        private static string Place( Access a ) => $"{Display( a.In.Owner )}.{a.In.Title}, line {a.In.Owner.LineOf( Pos( a ) )}";

        /// <summary>Finds ServerX() and ClientX() functions without a replication statement.</summary>
        private void CheckNames( ScriptClass c, List<Finding> findings )
        {
            if( !IsA( c, Owned ) && !HasOwner( c ) || !IsNetworked( c ) ) return;
            foreach( var f in c.Functions )
            {
                if( f.IsStateCode || f.State != null || f.IsNative || f.IsStatic || IsStub( f ) || f.Flags.Contains( "event" ) || DirectionOf( f ) != Direction.None ) continue;
                bool toServer = f.Name.StartsWith( "Server" ) && f.Name.Length > 6 && char.IsUpper( f.Name[6] );
                bool toClient = f.Name.StartsWith( "Client" ) && f.Name.Length > 6 && char.IsUpper( f.Name[6] );
                if( !toServer && !toClient || IsEngineEvent( f ) || FindFunction( ParentOf( c ), f.Name ) != null ) continue;
                var from = toServer ? Sides.Client : Sides.Server;
                var call = _CallsOf[f].Where( x => (SideAt( x ) & from) != 0 && (toClient || !SideAt( x ).HasFlag( Sides.Dedicated )) ).OrderBy( x => SideAt( x ).HasFlag( Sides.Dedicated ) == toClient ? 0 : 1 ).FirstOrDefault();
                // The server also reaches this code, so there's no need to replicate the call
                if( call == null ) continue;
                // Clients call it locally, so this is just a misleading name
                if( toClient && _CallsOf[f].Any( x => (SideAt( x ) & Sides.Client) != 0 ) ) continue;
                var finding = Report( findings, "not-in-block", toServer && (SideAt( call ) & ~from) == 0 ? Severity.Warning : Severity.Hint, c, f.Pos, f.Name.Length,
                    $"{f.Name} sounds like it runs on the {(toServer ? "server" : "player's own game")}, but it {(IsUnreal3 ? $"doesn't say {(toServer ? "server" : "client")} in front of function" : "isn't in a replication block")}. {(toServer && CanRun( f ) == Sides.Server ? "Clients that call it get nothing" : SideAt( call ) == Sides.Host ? "Only a player who hosts the game gets there, online players never run it" : "It runs wherever it's called")}.",
                    IsUnreal3 ? $"reliable {(toServer ? "server" : "client")} function {f.Name}"
                    : $"replication {{ reliable if ({(toServer ? "Role < ROLE_Authority" : "Role == ROLE_Authority")}) {f.Name}; }}" );
                finding.CanReplicate = !IsUnreal3;
                finding.Related.Add( (call.In.Owner, call.In.Owner.Tokens[call.Token].Pos, "Called here") );
                _Forgotten.Add( f );
            }
        }

        private void CheckCalls( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var call in _Calls )
            {
                var c = call.In.Owner;
                if( !report.Contains( c ) || call.Target == null || call.IsSuper ) continue;
                var side = SideAt( call );
                var token = c.Tokens[call.Token];
                var target = call.Target;
                var direction = DirectionOf( target );
                if( IsClient( side ) && direction == Direction.None && !target.IsSimulated && !_Forgotten.Contains( target ) && !HasStateVersion( call, side ) && (CanRun( target ) & side) == 0 && !IsStub( target )
                    && !(call.IsForeign && (HasClientVersion( target ) || ClientsMake( call.On ))) )
                {
                    bool serverDoesIt = _CallsOf[target].Any( x => (SideAt( x ) & Sides.Server) != 0 );
                    Report( findings, "call-does-nothing", IsUnused( call.In ) || serverDoesIt ? Severity.Hint : Severity.Warning, c, token.Pos, token.Length,
                        $"{Display( target.Owner )}.{target.Name} isn't simulated or replicated, so on a client this call does nothing. {(serverDoesIt ? "The server calls it from another line." : "Online only clients get to this line.")}",
                        _Whole.Contains( target.Owner ) ? $"Make {target.Name} simulated if clients should run it, or replicate it (Role < ROLE_Authority) if the server should."
                        : $"{Display( target.Owner )} is in another package, leave that one alone. Do the same thing in a simulated function of your own, or only call this on the server." );
                }
                else if( call.UsesResult && target.ReturnType != null
                    && (direction == Direction.ToServer && IsClient( side ) || direction == Direction.ToClient && IsServer( side )) )
                {
                    // Conditions with bNetDirty (or similar) can be false, in which case the function runs locally
                    var condition = FindReplicated( target.Owner, target.Name.ToLowerInvariant() )?.Condition;
                    bool always = condition == null || condition.Count <= 2;
                    Report( findings, "no-return-value", always ? Severity.Warning : Severity.Hint, c, token.Pos, token.Length,
                        $"{target.Name} runs on the other side{(always ? "" : " whenever its condition is true")}, and a replicated function never returns anything. This {(always ? "always" : "then")} gets 0, False or None.",
                        "Send the answer back with a second replicated function, or with a replicated variable." );
                }
            }

            foreach( var c in report )
            {
                foreach( var f in c.Functions )
                {
                    for( int i = f.From; i + 4 < f.To; ++i )
                    {
                        if( !c.Tokens[i].Is( "level" ) && !c.Tokens[i].Is( "worldinfo" ) || !c.Tokens[i + 1].Is( "." ) || !c.Tokens[i + 2].Is( "game" ) ) continue;
                        // Level.Game.X or DeathMatch(Level.Game).X
                        if( !c.Tokens[i + 3].Is( "." ) && !(c.Tokens[i + 3].Is( ")" ) && c.Tokens[i + 4].Is( "." )) ) continue;
                        // Level.Game.Class.Default works with None too, but it still logs an Accessed None
                        if( !IsClient( SideAt( f, i ) ) || f.Flags.Contains( "exec" ) && IsA( c, "cheatmanager" ) ) continue;
                        // Ladder and profile menus are only available in single player
                        if( IsA( c, "guicomponent", "guicontroller" ) && SinglePlayer.Any( c.Name.Contains ) ) continue;
                        Report( findings, "no-game-on-clients", IsA( c, "guicomponent", "guicontroller" ) || IsOffline( c ) ? Severity.Hint : Severity.Warning, c, c.Tokens[i + 2].Pos, 4,
                            $"Only the server has {c.Source.Substring( c.Tokens[i].Pos, c.Tokens[i].Length )}.Game. It's None for online players, so this gives an Accessed None.",
                            $"Use {c.Source.Substring( c.Tokens[i].Pos, c.Tokens[i].Length )}.GRI (the GameReplicationInfo), and put what clients need to know in there." );
                    }
                }
            }
        }

        private static readonly string[] SinglePlayer = { "sp_", "sptab", "tab_sp", "singleplayer", "draftteam", "tutorial", "instant", "iforce", "botconfig" };

        /// <summary>A = Spawn( class'NCSpark' ); A.RemoteRole = ROLE_SimulatedProxy;</summary>
        private static bool SetsRole( ScriptFunction f, int token )
        {
            var t = f.Owner.Tokens;
            if( token - 2 < f.From || !t[token - 1].Is( "=" ) ) return false;
            for( int i = token; i + 3 < f.To; ++i )
            {
                if( t[i].Is( t[token - 2].Text ) && t[i + 1].Is( "." ) && t[i + 2].Is( "remoterole" ) && t[i + 3].Is( "=" ) ) return true;
            }
            return false;
        }

        private void CheckSpawns( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var (f, spawned, token, _) in _Spawns )
            {
                if( !report.Contains( f.Owner ) || !IsServer( SideAt( f, token ) ) || !IsA( spawned, Effects ) || IsNetworked( spawned ) ) continue;
                if( Default( spawned, "remoterole" ) == null ) continue;
                // Emitters without sub-emitters only deal damage
                if( IsA( spawned, "emitter" ) && !Chain( spawned ).Any( x => x.Defaults.Keys.Any( k => k.StartsWith( "emitters" ) || k == "ambientsound" ) ) ) continue;
                // The listen server often has its own code path, while clients use PostNetReceive
                if( _SpawnsOf[spawned].Any( s => Related( s.In.Owner, f.Owner ) && (SideAt( s.In, s.Token ) & Sides.Client) != 0 ) ) continue;
                if( SetsRole( f, token ) ) continue;
                var t = f.Owner.Tokens[token];
                bool forHost = (SideAt( f, token ) & Sides.Dedicated) == 0;
                Report( findings, "effect-only-on-server", IsUnused( f ) || IsUnused( f.Owner ) ? Severity.Hint : Severity.Warning, f.Owner, t.Pos, t.Length,
                    forHost ? $"Only somebody who plays offline or hosts the game gets this {Display( spawned )}. Online players never see it."
                        : $"Only the server spawns this {Display( spawned )}, and its RemoteRole is ROLE_None. Online players never see it.",
                    $"Spawn it in a simulated function that clients run too, or give {Display( spawned )} RemoteRole=ROLE_SimulatedProxy." );
            }
        }

        #endregion
    }
}
