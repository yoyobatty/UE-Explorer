#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace NetCheck
{
    /// <summary>What the player who holds the gun misses while everything is fine for the others.</summary>
    public partial class NetChecker
    {
        private static readonly HashSet<string> SoundCalls = new HashSet<string> { "playownedsound", "playsound", "playfullsound", "clientplaysound", "demoplaysound" };

        /// <summary>AActor::execPlayOwnedSound on the server skips the player who owns it, their own game is supposed to play it.</summary>
        private void CheckOwnedSounds( ICollection<ScriptClass> report, List<Finding> findings )
        {
            string Sound( Call c )
            {
                var s = c.In.Owner;
                int from = c.Token + 2, end = s.Close( c.Token + 1 ), i = from;
                while( i < end && !s.Tokens[i].Is( "," ) ) i = s.Tokens[i].Is( "(" ) || s.Tokens[i].Is( "[" ) ? s.Close( i ) + 1 : i + 1;
                return string.Join( " ", s.Tokens.Skip( from ).Take( Math.Min( i, end ) - from ).Select( t => t.Text ) );
            }
            var heard = _Calls.Where( c => SoundCalls.Contains( c.Name ) && (SideAt( c ) & Sides.Owner) != 0 ).ToLookup( Sound );
            foreach( var call in _Calls )
            {
                var c = call.In.Owner;
                if( call.Name != "playownedsound" || !report.Contains( c ) ) continue;
                var side = SideAt( call );
                if( !side.HasFlag( Sides.Dedicated ) || (side & Sides.Owner) != 0 || IsServerOnly( c ) || IsUnused( call.In ) ) continue;
                if( !IsA( call.On, "weapon", "pawn" ) || IsMonster( call.On ) || IsForBots( call ) ) continue;
                // The same sound from somewhere that the player's own game does get to
                if( heard[Sound( call )].Any( x => Related( x.In.Owner, c ) ) ) continue;
                var t = c.Tokens[call.Token];
                Report( findings, "owner-misses-sound", Severity.Warning, c, t.Pos, t.Length,
                    "PlayOwnedSound skips the player who owns this, because their own game should play it. Only the server gets here, and that player never hears it.",
                    call.In.IsSimulated ? "Play it in a function that the player's own game runs too." : "Use PlaySound here, that goes to everybody." );
            }
        }

        /// <summary>if( AIController( Instigator.Controller ) != None ) in front of it, bots have no game of their own.</summary>
        private static bool IsForBots( Call call )
        {
            var c = call.In.Owner;
            for( int i = call.In.From; i < call.Token; ++i )
            {
                if( !c.Tokens[i].Is( "if" ) || !c.Tokens[i + 1].Is( "(" ) ) continue;
                int close = c.Close( i + 1 ), end = close + 1;
                if( end < call.In.To && c.Tokens[end].Is( "{" ) ) end = c.Close( end );
                else while( end < call.In.To && !c.Tokens[end].Is( ";" ) ) ++end;
                if( call.Token < close || call.Token > end ) continue;
                for( int k = i + 2; k < close; ++k )
                {
                    if( !c.Tokens[k].Is( "aicontroller" ) && !c.Tokens[k].Is( "bot" ) && !c.Tokens[k].Is( "xbot" ) || !c.Tokens[k + 1].Is( "(" ) ) continue;
                    int after = c.Close( k + 1 ) + 1;
                    if( after < close && c.Tokens[after].Is( "!=" ) ) return true;
                }
            }
            return false;
        }

        /// <summary>Clients run PostBeginPlay and PostNetBeginPlay both.</summary>
        private void CheckStarts( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var c in report )
            {
                var first = FindFunction( c, "PostBeginPlay" );
                var second = FindFunction( c, "PostNetBeginPlay" );
                if( first == null || second == null || first.Owner != c && second.Owner != c ) continue;
                foreach( var y in _CallsIn[second] )
                {
                    if( y.IsSuper || y.Target == null || y.Target.IsNative || (SideAt( y ) & Sides.Client) == 0 ) continue;
                    var x = _CallsIn[first].FirstOrDefault( z => !z.IsSuper && z.Target == y.Target && (SideAt( z ) & SideAt( y ) & Sides.Client) != 0 );
                    if( x == null || !_CallsIn[y.Target].Any( z => z.Name == "spawn" && (SideAt( z ) & Sides.Client) != 0 && !IsOnce( z ) ) ) continue;
                    // The other one may be in a parent, and that one can be stock code
                    var (here, there) = second.Owner == c ? (y, x) : (x, y);
                    var t = c.Tokens[here.Token];
                    var f = Report( findings, "runs-twice", Severity.Hint, c, t.Pos, t.Length,
                        $"{there.In.Name} calls {y.Target.Name} as well, and clients run both. It spawns everything twice.",
                        "Call it from one of the two. Replicated variables are only there in PostNetBeginPlay." );
                    f.Related.Add( (there.In.Owner, there.In.Owner.Tokens[there.Token].Pos, "The other time") );
                }
            }
        }

        /// <summary>if( Smoke == None ) Smoke = Spawn( ... ), the second time that does nothing.</summary>
        private static bool IsOnce( Call spawn )
        {
            var tokens = spawn.In.Owner.Tokens;
            int i = spawn.Token;
            if( i - 2 < spawn.In.From || !tokens[i - 1].Is( "=" ) ) return false;
            for( int k = spawn.In.From; k + 2 < i; ++k ) if( tokens[k].Is( tokens[i - 2].Text ) && (tokens[k + 1].Is( "==" ) || tokens[k + 1].Is( "!=" )) && tokens[k + 2].Is( "none" ) ) return true;
            return false;
        }

        private static string Arguments( Call c )
        {
            var tokens = c.In.Owner.Tokens;
            return string.Join( " ", tokens.Skip( c.Token + 1 ).Take( c.In.Owner.Close( c.Token + 1 ) - c.Token ).Select( t => t.Text ) );
        }

        /// <summary>A bool parameter that nobody ever gives anything but False.</summary>
        private bool IsAlwaysFalse( ScriptFunction f, string name )
        {
            int at = f.Params.FindIndex( p => p.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) && p.Type == "bool" );
            if( at < 0 ) return false;
            bool any = false;
            foreach( var call in _CallsOf[f] )
            {
                var c = call.In.Owner;
                int end = c.Close( call.Token + 1 ), start = call.Token + 2, index = 0;
                for( int i = start; i < end && index < at; ++i )
                {
                    if( c.Tokens[i].Is( "(" ) ) i = c.Close( i );
                    else if( c.Tokens[i].Is( "," ) )
                    {
                        ++index;
                        start = i + 1;
                    }
                }
                if( index == at && start < end && !c.Tokens[start].Is( "false" ) && !c.Tokens[start].Is( "," ) ) return false;
                any = true;
            }
            return any;
        }

        /// <summary>if( bReplicate &amp;&amp; ... ) ClientSetHeat( Heat ), and nobody ever asks for bReplicate.</summary>
        private bool IsNeverReached( Call call )
        {
            if( !IsServer( SideAt( call ) & Sides.Server ) ) return true;
            var tokens = call.In.Owner.Tokens;
            int i = call.Token - 1;
            while( i > call.In.From && !tokens[i].Is( ";" ) && !tokens[i].Is( "{" ) && !tokens[i].Is( "}" ) && !tokens[i].Is( "if" ) ) --i;
            if( tokens[i].Is( "{" ) && i > call.In.From && tokens[i - 1].Is( ")" ) ) while( i > call.In.From && !tokens[i].Is( "if" ) && !tokens[i].Is( ";" ) ) --i;
            if( !tokens[i].Is( "if" ) || !tokens[i + 1].Is( "(" ) ) return false;
            int close = call.In.Owner.Close( i + 1 );
            var condition = tokens.Skip( i + 2 ).Take( close - i - 2 ).ToList();
            if( condition.Any( t => t.Is( "||" ) ) ) return false;
            for( int k = 0; k < condition.Count; ++k )
            {
                bool isWhole = (k == 0 || condition[k - 1].Is( "&&" )) && (k + 1 == condition.Count || condition[k + 1].Is( "&&" ));
                if( isWhole && condition[k].Kind == TokenKind.Word && IsAlwaysFalse( call.In, condition[k].Text ) ) return true;
            }
            return false;
        }

        /// <summary>
        /// Both sides count something up by themselves, and then the server adds something that clients never hear about.
        /// Blocking a shot heats up the gun on the server only.
        /// </summary>
        private void CheckCounters( ICollection<ScriptClass> report, List<Finding> findings )
        {
            var silent = new Dictionary<ScriptFunction, bool>();
            // A function for the client that nothing on the server ever calls
            bool IsSilent( ScriptFunction f )
            {
                if( silent.TryGetValue( f, out bool known ) ) return known;
                var calls = _CallsOf[f].ToList();
                return silent[f] = calls.All( IsNeverReached );
            }
            bool TellsClient( ScriptFunction f ) => _CallsIn[f].Any( x => x.Target != null && DirectionOf( x.Target ) == Direction.ToClient && !IsSilent( x.Target ) );

            foreach( var group in _Accesses.GroupBy( a => a.Var ) )
            {
                var v = group.Key;
                if( !report.Contains( v.Owner ) || !IsA( v.Owner, "inventory", "pawn", "weaponfire" ) || v.Type != "int" && v.Type != "float" && v.Type != "byte" ) continue;
                if( FindReplicated( v.Owner, v.Name.ToLowerInvariant() ) != null || IsEngineVar( v ) || IsSetting( v ) ) continue;
                var writes = group.Where( a => a.IsWrite ).ToList();
                // The server corrects it now and then
                if( writes.Any( a => IsFromServer( a ) || DirectionOf( a.In ) == Direction.ToClient && !IsSilent( a.In ) ) ) continue;
                var shown = group.FirstOrDefault( a => a.IsRead && (ReadAt( a ) & Sides.Owner) != 0
                    && (!ReadAt( a ).HasFlag( Sides.Dedicated ) || a.In.Name.Equals( "ChargeBar", StringComparison.OrdinalIgnoreCase )) && !(DirectionOf( a.In ) == Direction.ToClient && IsSilent( a.In )) );
                if( shown == null ) continue;
                foreach( var w in writes )
                {
                    if( (SideAt( w ) & Sides.Owner) == 0 || !SideAt( w ).HasFlag( Sides.Dedicated ) || !IsCount( w ) ) continue;
                    var calls = _CallsOf[w.In].ToList();
                    var from = calls.OrderBy( x => x.In.Owner == w.In.Owner ? 0 : 1 ).FirstOrDefault( x => !x.IsSuper && report.Contains( x.In.Owner ) && IsServer( SideAt( x ) ) && SideAt( x ).HasFlag( Sides.Dedicated ) && !TellsClient( x.In ) && !IsUnused( x.In )
                        // The player's own game asked for it, and it already did the same by itself
                        && DirectionOf( x.In ) != Direction.ToServer
                        && !calls.Any( o => o != x && (SideAt( o ) & Sides.Owner) != 0 && Arguments( o ) == Arguments( x ) ) );
                    if( from == null ) continue;
                    var t = from.In.Owner.Tokens[from.Token];
                    var f = Report( findings, "counts-apart", Severity.Hint, from.In.Owner, t.Pos, t.Length,
                        $"{w.In.Name} changes {v.Name}, and clients keep their own {v.Name}. Only the server gets to this line, and after it the two don't match anymore ({Place( shown )}).",
                        $"Send {v.Name} to the player with a replicated function after this, or put it in the replication block." );
                    f.CanReplicate = false;
                    f.Related.Add( (shown.In.Owner, Pos( shown ), "The player's own game uses it here") );
                    break;
                }
            }
        }

        /// <summary>X += 1, X--, ++X, X = FClamp( X + 1, 0, 10 )</summary>
        private static bool IsCount( Access a )
        {
            var tokens = a.In.Owner.Tokens;
            if( a.Token + 1 >= tokens.Length ) return false;
            if( a.Token > a.In.From && (tokens[a.Token - 1].Is( "++" ) || tokens[a.Token - 1].Is( "--" )) ) return true;
            var next = tokens[a.Token + 1];
            if( next.Is( "+=" ) || next.Is( "-=" ) || next.Is( "++" ) || next.Is( "--" ) ) return true;
            if( !next.Is( "=" ) ) return false;
            for( int i = a.Token + 2; i < a.In.To && !tokens[i].Is( ";" ); ++i ) if( tokens[i].Is( tokens[a.Token].Text ) ) return true;
            return false;
        }
    }
}
