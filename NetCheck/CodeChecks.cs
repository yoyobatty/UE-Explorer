#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace NetCheck
{
    // Checks that are not related to replication, e.g. broken mutator chains and infinite loops.
    // Tools/UScriptLint/uclint.py in the UT2004 repo implements the same checks. tests/test_code.py compares both.
    public partial class NetChecker
    {
        // Functions that mutators and game rules must pass on to the next one in the chain
        private static readonly HashSet<string> MutatorChain = new HashSet<string>
        {
            "mutate", "modifylogin", "notifylogout", "modifyplayer", "getdefaultweapon", "getinventoryclassoverride", "addmutator", "newrecommendcombo",
            "alwayskeep", "isrelevant", "playerchangedclass", "parsechatpercvar", "mutatorfillplayinfo", "overridedownload", "servertraveling",
            "canentervehicle", "driverenteredvehicle", "canleavevehicle", "driverleftvehicle"
        };
        private static readonly HashSet<string> RulesChain = new HashSet<string>
        {
            "addgamerules", "findplayerstart", "getrules", "handlerestartgame", "checkendgame", "checkscore", "overridepickupquery", "preventdeath",
            "preventsever", "scoreobjective", "scorekill", "criticalplayer", "netdamage"
        };
        // GameRules that never return False in these override the rest of the chain on purpose. Don't report those
        private static readonly HashSet<string> Decides = new HashSet<string> { "overridepickupquery", "preventdeath", "preventsever", "criticalplayer", "handlerestartgame" };
        private static readonly HashSet<string> WantSuper = new HashSet<string>
        {
            "prebeginplay", "postbeginplay", "postnetbeginplay", "beginplay", "destroyed", "reset", "setinitialstate", "postnetreceive", "gainedchild", "lostchild"
        };
        private static readonly HashSet<string> EveryFrame = new HashSet<string>
        {
            "tick", "playertick", "postrender", "drawhud", "renderoverlays", "prerender", "rendertexture", "drawhudpassa", "drawhudpassb", "drawhudpassc",
            "drawhudpassd", "playercalcview", "calcview", "specialcalcview", "modetick", "weapontick", "postrender2d"
        };
        // Classes the console searches for exec functions
        private static readonly string[] HearsConsole =
        {
            "playercontroller", "pawn", "inventory", "hud", "interaction", "cheatmanager", "adminbase", "playerinput", "gameinfo", "console",
            "guicontroller", "basegui", "admin", "vehicle"
        };

        private static Regex Find_( string pattern ) => new Regex( pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant );

        private static readonly Regex Walkers = Find_( @"\bforeach\s+(?:\w+\s*\.\s*)?(AllActors|DynamicActors|AllObjects)\s*\(" );
        private static readonly Regex Loads = Find_( @"\bDynamicLoadObject\s*\(" );

        /// <summary>Runs the checks that also matter offline. Can be called without calling Check() first.</summary>
        public List<Finding> CheckCode( ICollection<ScriptClass> report )
        {
            foreach( var c in report ) if( !_Classes.ContainsKey( c.Name ) ) _Classes[c.Name] = c;
            var findings = new List<Finding>();
            var execs = new HashSet<string>( HearsConsole.SelectMany( x => Chain( Find( x ) ) ).Concat( _Classes.Values.Where( x => x != null ).ToList().Where( x => IsA( x, HearsConsole ) ).SelectMany( Chain ) ).Select( x => x.Name ) );
            foreach( var c in report )
            {
                foreach( var f in c.Functions.Where( x => !x.IsStateCode && x.HasBody ) )
                {
                    CheckChain( c, f, findings );
                    CheckSuper( c, f, findings );
                    CheckFrame( c, f, findings );
                }
                foreach( var f in c.Functions.Where( x => !x.IsStateCode && x.State == null && x.Flags.Contains( "exec" ) ) )
                {
                    if( IsA( c, HearsConsole ) || execs.Contains( c.Name ) || !IsA( c, "object" ) ) continue;
                    Report( findings, "dead-exec", Severity.Warning, c, f.Pos, f.Name.Length,
                        $"The console never looks for commands in a {Display( c )}, so typing {f.Name} does nothing.",
                        "Put it in a PlayerController, Pawn, weapon, HUD, Interaction or the GameInfo. A mutator can use Mutate() instead, players type \"mutate something\" for that." );
                }
                CheckLoops( c, findings );
                CheckDefaults( c, findings );
            }
            return findings.Where( f => !IsMuted( f ) ).OrderBy( f => f.Class.Path ).ThenBy( f => f.Pos ).ToList();
        }

        private static bool CallsSuper( string body, string name ) => Find_( @"\bsuper\s*(?:\(\s*\w+\s*\))?\s*\.\s*" + name + @"\b" ).IsMatch( body );

        private void CheckChain( ScriptClass c, ScriptFunction f, List<Finding> findings )
        {
            string name = f.Name.ToLowerInvariant();
            bool isMutator = IsA( c, "mutator" ) && MutatorChain.Contains( name );
            if( !isMutator && !(IsA( c, "gamerules" ) && RulesChain.Contains( name )) || f.State != null || c.Name == "mutator" || c.Name == "gamerules" ) return;
            string body = c.BodyOf( f );
            if( !isMutator && Decides.Contains( name ) && !Find_( @"\breturn\s+false\b" ).IsMatch( body ) ) return;
            string next = isMutator ? "NextMutator" : "NextGameRules";
            if( CallsSuper( body, name ) || Find_( $@"\b{next}\s*\.\s*{name}\b" ).IsMatch( body ) ) return;
            string what = isMutator ? "mutator" : "game rule";
            Report( findings, "cut-chain", Severity.Warning, c, f.Pos, f.Name.Length,
                $"{f.Name} never gets passed on. Every {what} that was added after this one stops working.",
                $"Call Super.{f.Name}() with the same parameters{(f.ReturnType != null ? ", and return what it says when yours has nothing to say" : "")}." );
        }

        private void CheckSuper( ScriptClass c, ScriptFunction f, List<Finding> findings )
        {
            string name = f.Name.ToLowerInvariant();
            if( !WantSuper.Contains( name ) || f.State != null || f.IsStatic || CallsSuper( c.BodyOf( f ), name ) ) return;
            var parent = Chain( c ).Skip( 1 ).SelectMany( x => x.Functions ).FirstOrDefault( x => !x.IsStateCode && x.State == null && x.Name.Equals( f.Name, StringComparison.OrdinalIgnoreCase ) );
            if( parent == null || parent.IsEmpty || parent.Owner.Name == "actor" || parent.Owner.Name == "object" ) return;
            Report( findings, "missing-super", Severity.Hint, c, f.Pos, f.Name.Length,
                $"{Display( parent.Owner )} does something in {parent.Name} too, and that doesn't happen anymore.",
                $"Call Super.{f.Name}(), or leave it out on purpose if you don't want what {Display( parent.Owner )} does there." )
                .Related.Add( (parent.Owner, parent.Pos, "This one gets skipped") );
        }

        private void CheckFrame( ScriptClass c, ScriptFunction f, List<Finding> findings )
        {
            if( !EveryFrame.Contains( f.Name.ToLowerInvariant() ) ) return;
            string body = c.BodyOf( f );
            int start = c.BodyStart( f );
            foreach( Match m in Walkers.Matches( body ) )
            {
                var word = m.Groups[1];
                bool isRare = IsGuarded( body, m.Index );
                Report( findings, "slow-every-frame", isRare ? Severity.Hint : Severity.Warning, c, start + word.Index, word.Length,
                    $"{f.Name} runs every frame, and {word.Value} goes through every {(word.Value.Equals( "AllObjects", StringComparison.OrdinalIgnoreCase ) ? "object in memory" : "actor in the map")} each time. On a big map that costs a lot of fps.",
                    "Do it in a Timer a few times a second and remember what it found, or let the actors tell you when they spawn. RadiusActors or ChildActors are fine if you only need the ones close by or your own." );
            }
            foreach( Match m in Loads.Matches( body ) )
            {
                Report( findings, "slow-every-frame", Severity.Hint, c, start + m.Index, "DynamicLoadObject".Length,
                    $"{f.Name} runs every frame, and DynamicLoadObject looks the thing up again each time.",
                    "Load it once in PostBeginPlay and keep it in a variable." );
            }
        }

        /// <summary>Returns true if the call is inside a conditional block, i.e. it might not get executed every time.</summary>
        private static bool IsGuarded( string body, int at )
        {
            foreach( Match m in Find_( @"\b(if|case)\b" ).Matches( body ) )
            {
                if( m.Index >= at ) break;
                if( m.Value.Equals( "case", StringComparison.OrdinalIgnoreCase ) ) return true;
                int i = Flow.Space( body, m.Index + 2, body.Length );
                if( i >= body.Length || body[i] != '(' ) continue;
                var flow = new Flow( body, true );
                if( flow.Statement( m.Index, body.Length ).End > at ) return true;
                // Early returns such as if( X ) return; count too
                if( Find_( @"\breturn\b" ).IsMatch( body.Substring( m.Index, flow.Statement( m.Index, body.Length ).End - m.Index ) ) ) return true;
            }
            return false;
        }

        #region Loops

        // State code runs until it hits a latent function. The engine aborts loops without one after 10 million iterations.
        private void CheckLoops( ScriptClass c, List<Finding> findings )
        {
            foreach( var state in c.Functions.Where( x => x.IsStateCode ) )
            {
                string t = c.Code;
                int start = c.BodyStart( state ), end = c.BodyEnd( state );
                var labels = new Dictionary<string, int>();
                int first = -1;
                foreach( Match m in Find_( @"(?m)^[ \t]*(\w+)[ \t]*:(?!:)" ).Matches( t.Substring( start, end - start ) ) )
                {
                    string label = m.Groups[1].Value.ToLowerInvariant();
                    if( label == "default" || label == "case" ) continue;
                    if( first < 0 ) first = start + m.Groups[1].Index;
                    labels[label] = start + m.Index + m.Length;
                }
                if( first < 0 ) continue;

                var walk = new Flow( t, false );
                walk.Sequence( first, end );
                foreach( var loop in walk.Loops )
                {
                    if( loop.IsBounded( t ) || loop.Yields( t, false ) ) continue;
                    bool isWeak = loop.Yields( t, true );
                    Report( findings, "endless-loop", isWeak ? Severity.Hint : Severity.Warning, c, loop.Start, loop.Kind.Length,
                        isWeak ? $"The only thing that holds this loop is {string.Join( " or ", loop.WeakCalls( t ) )}, and that comes back right away when there's nothing to wait for. Then the game hangs and says \"Runaway loop\"."
                            : "This loop can go round without a Sleep() or anything else that waits. The game hangs and says \"Runaway loop\".",
                        "Put a Sleep(0.1) in it, on every way through the loop." );
                }

                string source = c.Source.Substring( first, end - first );
                foreach( Match m in Find_( @"\bgoto\s*\(?\s*'?(\w+)|\bgotostate\s*\(\s*''\s*,\s*'(\w+)'" ).Matches( source ) )
                {
                    string label = (m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).Value.ToLowerInvariant();
                    int at = first + m.Index;
                    if( !labels.TryGetValue( label, out int from ) || from >= at || char.IsWhiteSpace( t[at] ) || Flow.PathYields( t.Substring( 0, end ), false, from, at ) ) continue;
                    bool isWeak = Flow.PathYields( t.Substring( 0, end ), true, from, at );
                    Report( findings, "endless-loop", isWeak ? Severity.Hint : Severity.Warning, c, at, m.Value.StartsWith( "gotostate", StringComparison.OrdinalIgnoreCase ) ? 9 : 4,
                        isWeak ? $"This goes back to {label}, and what's in between doesn't always wait. Then the game hangs and says \"Runaway loop\"."
                            : $"This goes back to {label} with nothing in between that waits. The game hangs and says \"Runaway loop\".",
                        "Put a Sleep(0.1) in front of it." );
                }
            }

            foreach( var f in c.Functions.Where( x => !x.IsStateCode && x.HasBody ) )
            {
                string body = c.BodyOf( f );
                var flow = new Flow( body, true );
                flow.Sequence( 0, body.Length );
                foreach( var loop in flow.Loops )
                {
                    if( loop.Kind == "foreach" ) continue;
                    string inside = body.Substring( loop.From, loop.To - loop.From ), test = loop.Test;
                    if( Find_( @"\b(break|return|goto)\b" ).IsMatch( inside ) ) continue;
                    if( loop.Kind == "for" )
                    {
                        var parts = loop.Test.Split( ';' );
                        if( parts.Length != 3 || parts[1].Trim() != "" && parts[2].Trim() != "" ) continue;
                        test = parts[1];
                        inside += ";" + parts[2];
                    }
                    string plain = test.Trim().ToLowerInvariant();
                    bool isForever = loop.Kind == "do" ? plain == "false" || plain == "0" : plain == "" || plain == "true" || plain == "1";
                    var names = Flow.NamesIn( test );
                    if( !isForever && (test.Contains( "(" ) || names.Count == 0 || Flow.Changes( names, inside + ";" + test )) ) continue;
                    bool mayChange = !isForever && Find_( @"(?<![\.\w])\w+\s*\(" ).IsMatch( inside );
                    Report( findings, "endless-loop", mayChange ? Severity.Hint : Severity.Warning, c, c.BodyStart( f ) + loop.Start, loop.Kind.Length,
                        isForever ? "Nothing ends this loop, there's no break or return in it. The game hangs and says \"Runaway loop\"."
                            : $"Nothing in this loop changes {string.Join( " or ", names )}{(mayChange ? ", unless one of the functions in it does" : "")}, so it never ends. The game hangs and says \"Runaway loop\".",
                        isForever ? "Give it a way out, or use for() with a maximum." : "Change it in the loop, or use for()." );
                }
            }
        }

        private class Loop
        {
            public string Kind, Test;
            public int Start, From, To;
            public List<(string Test, bool Holds)> Around;

            /// <summary>Returns true if the loop terminates by itself (foreach, counting for, or a condition the body changes).</summary>
            public bool IsBounded( string t )
            {
                if( Kind == "foreach" ) return true;
                string test = Test, inside = t.Substring( From, To - From );
                if( Kind == "for" )
                {
                    var parts = Test.Split( ';' );
                    if( parts.Length == 3 )
                    {
                        if( parts[1].Trim() != "" && parts[2].Trim() != "" ) return true;
                        test = parts[1];
                        inside += ";" + parts[2];
                    }
                    else inside += ";";
                }
                if( test.Contains( "(" ) || test.Trim() == "" ) return false;
                var names = Flow.NamesIn( test );
                return names.Count > 0 && Flow.Changes( names, inside + ";" + test );
            }

            public bool Yields( string t, bool weak )
            {
                var flow = new Flow( t, weak, Kind == "while" ? Around.Concat( new[] { (Test, true) } ) : Around );
                return Kind == "do" ? flow.Statement( From, To ).Yields : flow.Sequence( From, To );
            }

            public IEnumerable<string> WeakCalls( string t ) => Find_( @"(?<![\.\w])(\w+)\s*\(" ).Matches( t.Substring( From, To - From ) ).Cast<Match>()
                .Select( m => m.Groups[1].Value ).Where( x => Flow.WaitsSometimes.Contains( x.ToLowerInvariant() ) ).Distinct( StringComparer.OrdinalIgnoreCase ).OrderBy( x => x, StringComparer.Ordinal );
        }

        /// <summary>Checks if every path through the statements hits a latent function or leaves the loop.</summary>
        private class Flow
        {
            private static readonly HashSet<string> Waits = new HashSet<string> { "sleep", "moveto", "finishrotation", "finishinterpolation" };
            // These return immediately if there is nothing to wait for (no goal, already on the ground, no animation playing).
            public static readonly HashSet<string> WaitsSometimes = new HashSet<string> { "movetoward", "waitforlanding", "finishanim", "waittoseeenemy" };
            private static readonly Regex Exit = Find_( @"\b(break|return|goto|stop)\b|\b(gotostate|whattodonext|destroy)\s*\(" );
            private static readonly Regex Keyword = Find_( @"\G(if|while|for|foreach|switch|do|else)\b" );
            private static readonly Regex Label = Find_( @"\G(\w+)\s*:(?!:)" );

            private readonly string t;
            private readonly bool _Weak;
            private readonly List<(string Test, bool Holds)> _Around;
            private string _Guard;
            public readonly List<Loop> Loops = new List<Loop>();

            public Flow( string text, bool weak, IEnumerable<(string, bool)> around = null )
            {
                t = text;
                _Weak = weak;
                _Around = new List<(string, bool)>( around ?? new (string, bool)[0] );
            }

            public static int Space( string t, int i, int end )
            {
                while( i < end && char.IsWhiteSpace( t[i] ) ) ++i;
                return i;
            }

            /// <summary>Returns the index after the bracket that closes the one at @i.</summary>
            private static int Round( string t, int i, int end )
            {
                for( int depth = 0; i < end; ++i )
                {
                    if( t[i] == '(' ) ++depth;
                    else if( t[i] == ')' && --depth == 0 ) return i + 1;
                }
                return end;
            }

            private static int Curly( string t, int i, int end )
            {
                for( int depth = 0; i < end; ++i )
                {
                    if( t[i] == '{' ) ++depth;
                    else if( t[i] == '}' && --depth == 0 ) return i;
                }
                return end;
            }

            private static string Inside( string t, int open, int close ) => close - 1 > open ? t.Substring( open + 1, close - open - 2 ) : "";
            private static bool IsWord( string t, int i, string word, int end ) => i + word.Length <= end && string.Compare( t, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase ) == 0
                && (i + word.Length >= t.Length || !char.IsLetterOrDigit( t[i + word.Length] ) && t[i + word.Length] != '_');

            /// <summary>MoveToward(X) only waits if X was checked for None first.</summary>
            private bool HasGoal( string goal )
            {
                goal = goal.Trim();
                if( goal == "" ) return false;
                string a = Regex.Escape( goal );
                bool isTarget = goal.Equals( "MoveTarget", StringComparison.OrdinalIgnoreCase );
                foreach( var (test, holds) in _Around )
                {
                    if( holds && (Find_( $@"\b{a}\s*!=\s*none\b" ).IsMatch( test ) || Find_( $@"\b(canreach|actorreachable)\s*\(\s*{a}\s*\)" ).IsMatch( test )
                        || isTarget && Find_( @"\b(findbestpathtoward|findpathtoward)\s*\(" ).IsMatch( test )) ) return true;
                    if( !holds && (Find_( $@"^\s*{a}\s*==\s*none\s*$" ).IsMatch( test ) || Find_( $@"^\s*!\s*(canreach|actorreachable)\s*\(\s*{a}\s*\)\s*$" ).IsMatch( test )
                        || isTarget && Find_( @"^\s*!\s*(findbestpathtoward|findpathtoward)\s*\(" ).IsMatch( test )) ) return true;
                }
                return false;
            }

            private bool IsWaiting( string text )
            {
                if( Exit.IsMatch( text ) ) return true;
                foreach( Match m in Find_( @"(?<![\.\w])(\w+)\s*\(" ).Matches( text ) )
                {
                    string name = m.Groups[1].Value.ToLowerInvariant();
                    if( Waits.Contains( name ) || _Weak && WaitsSometimes.Contains( name ) ) return true;
                    int open = m.Index + m.Length - 1;
                    if( name == "movetoward" && HasGoal( Inside( text, open, Round( text, open, text.Length ) ).Split( ',' )[0] ) ) return true;
                }
                return false;
            }

            private (int End, bool Yields) Under( string test, bool holds, int i, int end )
            {
                _Around.Add( (test, holds) );
                var result = Statement( i, end );
                _Around.RemoveAt( _Around.Count - 1 );
                return result;
            }

            public (int End, bool Yields) Statement( int i, int end )
            {
                i = Space( t, i, end );
                if( i >= end ) return (end, false);
                if( t[i] == '{' )
                {
                    int close = Curly( t, i, end );
                    return (Math.Min( close + 1, end ), Sequence( i + 1, close ));
                }
                if( t[i] == ';' ) return (i + 1, false);
                var m = Keyword.Match( t, i );
                if( m.Success && (i == 0 || !char.IsLetterOrDigit( t[i - 1] ) && t[i - 1] != '_' && t[i - 1] != '.') )
                {
                    string word = m.Value.ToLowerInvariant();
                    int j = Space( t, m.Index + m.Length, end );
                    if( word == "if" )
                    {
                        int open = j, after = Round( t, open, end );
                        string test = Inside( t, open, after );
                        var yes = Under( test, true, after, end );
                        // Runaway loop guard: if( Level.TimeSeconds - LastTime < 0.1 ) Sleep(0.1);
                        if( yes.Yields && Find_( @"\blevel\s*\.\s*timeseconds\s*-\s*\w+\s*<" ).IsMatch( test ) ) return (yes.End, true);
                        int k = Space( t, yes.End, end );
                        if( IsWord( t, k, "else", end ) )
                        {
                            var no = Under( test, false, k + 4, end );
                            return (no.End, yes.Yields && no.Yields);
                        }
                        // Code after if( !Found ) { break; } only runs if we found something
                        if( Find_( @"\b(break|return|goto|stop)\b" ).IsMatch( t.Substring( open, yes.End - open ) ) ) _Guard = test;
                        return (yes.End, false);
                    }
                    if( word == "else" ) return Statement( j, end );
                    if( word == "do" )
                    {
                        var body = Statement( j, end );
                        int stop = body.End, k = Space( t, body.End, end );
                        string test = "";
                        if( IsWord( t, k, "until", end ) )
                        {
                            int open = t.IndexOf( '(', k, end - k );
                            int after = open >= 0 ? Round( t, open, end ) : end;
                            if( open >= 0 ) test = Inside( t, open, after );
                            k = Space( t, after, end );
                            stop = k < end && t[k] == ';' ? k + 1 : k;
                        }
                        Loops.Add( new Loop { Kind = "do", Start = i, Test = test, From = j, To = stop, Around = _Around.ToList() } );
                        return (stop, body.Yields);
                    }
                    else
                    {
                        int open = word == "foreach" ? t.IndexOf( '(', j, end - j ) : j;
                        if( open < 0 ) return (end, false);
                        int after = Round( t, open, end );
                        string test = Inside( t, open, after );
                        int stop = Under( word == "while" ? test : "", true, after, end ).End;
                        if( word != "switch" ) Loops.Add( new Loop { Kind = word, Start = i, Test = test, From = Space( t, after, end ), To = stop, Around = _Around.ToList() } );
                        return (stop, false);
                    }
                }
                var label = Label.Match( t, i );
                if( label.Success && !IsCase( label ) ) return Statement( label.Index + label.Length, end );

                int at = i;
                for( int depth = 0; at < end; ++at )
                {
                    if( t[at] == '(' || t[at] == '[' ) ++depth;
                    else if( t[at] == ')' || t[at] == ']' ) --depth;
                    else if( (t[at] == ';' || t[at] == '{') && depth <= 0 ) break;
                }
                return (Math.Min( at + 1, end ), IsWaiting( t.Substring( i, at - i ) ));
            }

            private static bool IsCase( Match label ) => label.Groups[1].Value.Equals( "default", StringComparison.OrdinalIgnoreCase ) || label.Groups[1].Value.Equals( "case", StringComparison.OrdinalIgnoreCase );

            public bool Sequence( int i, int end )
            {
                bool yields = false;
                int before = _Around.Count;
                while( (i = Space( t, i, end )) < end )
                {
                    _Guard = null;
                    var one = Statement( i, end );
                    i = one.End;
                    yields |= one.Yields;
                    if( _Guard != null ) _Around.Add( (_Guard, false) );
                    _Guard = null;
                }
                _Around.RemoveRange( before, _Around.Count - before );
                return yields;
            }

            /// <summary>Returns true if there is a latent call between @i and the goto.</summary>
            public static bool PathYields( string t, bool weak, int i, int to )
            {
                int end = t.Length;
                var around = new List<(string, bool)>();
                while( true )
                {
                    i = Space( t, i, to );
                    if( i >= to ) return false;
                    var one = new Flow( t, weak, around ).Statement( i, end );
                    if( one.End <= to )
                    {
                        if( one.Yields ) return true;
                        i = one.End;
                        continue;
                    }
                    if( t[i] == '{' ) { ++i; continue; }
                    var m = Keyword.Match( t, i );
                    if( m.Success )
                    {
                        string word = m.Value.ToLowerInvariant();
                        int k = Space( t, i + m.Length, end );
                        if( word == "if" )
                        {
                            int after = Round( t, k, end ), stop = new Flow( t, weak, around ).Statement( after, end ).End;
                            around.Add( (Inside( t, k, after ), to < stop) );
                            i = to < stop ? after : Space( t, stop, end ) + 4;
                        }
                        else if( word == "do" || word == "else" ) i = k;
                        else
                        {
                            int open = t.IndexOf( '(', k );
                            i = open >= 0 ? Round( t, open, end ) : end;
                            if( word == "while" && open >= 0 ) around.Add( (Inside( t, open, i ), true) );
                        }
                        continue;
                    }
                    var label = Label.Match( t, i );
                    if( !label.Success || IsCase( label ) ) return false;
                    i = label.Index + label.Length;
                }
            }

            private static readonly HashSet<string> NotNames = new HashSet<string> { "none", "true", "false", "self", "default", "class" };

            public static List<string> NamesIn( string test ) => Find_( @"\b[A-Za-z_]\w*" ).Matches( test ).Cast<Match>().Select( m => m.Value )
                .Where( x => !NotNames.Contains( x.ToLowerInvariant() ) ).Distinct( StringComparer.OrdinalIgnoreCase ).OrderBy( x => x, StringComparer.Ordinal ).ToList();

            /// <summary>Returns true if this code assigns, increments, or passes one of these variables.</summary>
            public static bool Changes( List<string> names, string code ) => names.Any( x =>
                Find_( $@"\b{x}\s*(\[[^\]]*\]\s*)?(=(?!=)|\+\+|--|[-+*/]=)|(\+\+|--)\s*{x}\b|\b{x}\s*\.\s*(remove|insert|length\s*=)|[(,]\s*{x}\s*[,)]" ).IsMatch( code )
                || Find_( $@"\b{x}\s*(\[[^\]]*\]\s*)?\.\s*\w+\s*\(" ).IsMatch( code ) );
        }

        #endregion
        #region Default properties

        private static readonly Regex Begin = Find_( @"^begin\s+object\b(.*)" ), Assign = Find_( @"^(\w+)\s*(?:[(\[]\s*\d*\s*[)\]])?\s*=\s*(.*)$" );

        /// <summary>UProperty::ImportText ignores anything it cannot parse, and UCC does not warn about it.</summary>
        private void CheckDefaults( ScriptClass c, List<Finding> findings )
        {
            var objects = new Stack<ScriptClass>();
            foreach( var (pos, raw) in c.DefaultLines() )
            {
                string line = raw.Trim();
                int at = pos + raw.IndexOf( line, StringComparison.Ordinal );
                var begin = Begin.Match( line );
                if( begin.Success )
                {
                    var type = Find_( @"\bclass\s*=\s*(?:\w+\.)?(\w+)" ).Match( begin.Groups[1].Value );
                    objects.Push( type.Success ? Find( type.Groups[1].Value.ToLowerInvariant() ) : null );
                    continue;
                }
                if( Find_( @"^end\s+object\b" ).IsMatch( line ) )
                {
                    if( objects.Count > 0 ) objects.Pop();
                    continue;
                }
                var m = Assign.Match( line );
                var owner = objects.Count > 0 ? objects.Peek() : c;
                if( !m.Success || owner == null || m.Groups[1].Value.Equals( "name", StringComparison.OrdinalIgnoreCase ) ) continue;
                string name = m.Groups[1].Value, value = m.Groups[2].Value.TrimEnd( ' ', '\t', ';' );
                if( value == "" || value.StartsWith( "(" ) || value.Equals( "none", StringComparison.OrdinalIgnoreCase ) ) continue;
                var declared = Chain( owner ).FirstOrDefault( x => x.Declared.Types.ContainsKey( name.ToLowerInvariant() ) );
                if( declared == null ) continue;
                string kind = declared.Declared.Types[name.ToLowerInvariant()];
                // Different classes can declare enums with the same name
                var values = Chain( owner ).Concat( Chain( declared ) ).Select( x => x.Declared.Enums.TryGetValue( kind, out var e ) ? e : null ).FirstOrDefault( x => x != null );
                bool isConst = Chain( owner ).Any( x => x.Declared.Consts.Contains( value.ToLowerInvariant() ) );
                string problem = WrongDefault( kind, values, name, value, out string fix );
                if( problem == null ) continue;
                if( isConst )
                {
                    problem += $" {value} is a const, and those don't work in defaultproperties.";
                    fix = "Write the number itself.";
                }
                Report( findings, "default-value", Severity.Warning, c, at, name.Length, problem, fix );
            }
        }

        private static string WrongDefault( string kind, HashSet<string> values, string name, string value, out string fix )
        {
            string keeps = $"{name} doesn't get this value, it keeps the one from the parent class. ";
            ReadToken( value, out string token, out string rest );
            rest = rest.Trim();
            string Half( string got ) => $"{name} becomes {got}, UCC ignores the \"{rest}\" after it.";
            fix = "Take out what's behind the value.";
            if( kind == "bool" )
            {
                if( new[] { "true", "false", "1", "0" }.Contains( token.ToLowerInvariant() ) ) return rest != "" ? Half( token ) : null;
                fix = "Use True or False.";
                return keeps + "A bool only takes True, False, 1 or 0.";
            }
            if( kind == "name" )
            {
                fix = $"{name}=\"{value.Trim( '\'', '"', ' ' )}\"";
                if( value.StartsWith( "'" ) ) return $"{name} becomes a single ' here. Names only go in single quotes in code.";
                return rest.Trim( ' ', '\'', '\t' ) != "" ? Half( token ) : null;
            }
            if( kind == "int" )
            {
                var number = Regex.Match( value, "^[-0-9]+" );
                fix = "Write a whole number.";
                if( !number.Success ) return keeps + $"{value} isn't a number.";
                rest = value.Substring( number.Length ).Trim();
                return rest == "" || Regex.IsMatch( rest, @"^\.0*f?$", RegexOptions.IgnoreCase ) ? null : Half( Regex.Match( value, @"^-?\d*" ).Value );
            }
            if( kind == "float" )
            {
                var number = Regex.Match( value, @"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?" );
                fix = "Write the number itself, there's no maths in defaultproperties.";
                if( !number.Success ) return $"{name} becomes 0, {value} isn't a number.";
                rest = value.Substring( number.Length ).Trim();
                return rest == "" || rest == "f" || rest == "F" ? null : Half( number.Value );
            }
            if( values != null )
            {
                if( values.Contains( token.ToLowerInvariant() ) ) return rest != "" ? Half( token ) : null;
                fix = "Use one of: " + string.Join( ", ", values.Take( 12 ) ).ToUpperInvariant() + (values.Count > 12 ? ", ..." : "");
                return keeps + (token.All( char.IsDigit ) ? $"{kind} is an enum, it wants the name and not the number." : $"{token} isn't in {kind}.");
            }
            if( kind == "byte" )
            {
                var number = Regex.Match( value, @"^\d+" );
                fix = "Write a number from 0 to 255.";
                if( !number.Success ) return keeps + $"{value} isn't a number from 0 to 255.";
                rest = value.Substring( number.Length ).Trim();
                if( !int.TryParse( number.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n ) || n > 255 ) return $"{name} becomes {n % 256}, a byte only goes up to 255.";
                return rest == "" || Regex.IsMatch( rest, @"^\.0*f?$", RegexOptions.IgnoreCase ) ? null : Half( number.Value );
            }
            return null;
        }

        /// <summary>Tokenizes the same way as ReadToken in UnProp.cpp.</summary>
        private static void ReadToken( string value, out string token, out string rest )
        {
            var m = Regex.Match( value, "^\"([^\"]*)\"?|^[A-Za-z0-9][A-Za-z0-9_\\-]*|^." );
            token = m.Groups[1].Success ? m.Groups[1].Value : m.Value;
            rest = value.Substring( m.Length );
        }

        #endregion
    }

    public class Declarations
    {
        /// <summary>Maps lower case variable names to types. For arrays, we store the element type.</summary>
        public Dictionary<string, string> Types = new Dictionary<string, string>();
        public Dictionary<string, HashSet<string>> Enums = new Dictionary<string, HashSet<string>>();
        public HashSet<string> Consts = new HashSet<string>();
    }
}
