#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NetCheck
{
    public enum TokenKind { Word, Number, Text, Name, Symbol }

    public struct Token
    {
        public TokenKind Kind;
        public int Pos, Length;
        /// <summary>Lower case text. For names, this is the text between the quotes.</summary>
        public string Text;

        public bool Is( string text ) => Kind != TokenKind.Text && Kind != TokenKind.Name && Text == text;
    }

    /// <summary>Direction of a replication statement.</summary>
    public enum Direction { None, Unknown, ToServer, ToClient }

    public class ScriptVar
    {
        public string Name, Type;
        /// <summary>Name of an inline enum (var enum EColor { ... } X). The type of these variables is byte.</summary>
        public string EnumName;
        public int Pos;
        public bool IsDynamicArray;
        public HashSet<string> Flags = new HashSet<string>();
        public ScriptClass Owner;
    }

    public class ScriptParam
    {
        public string Name, Type;
        public bool IsOut, IsDynamicArray, IsStaticArray;
    }

    public class ScriptFunction
    {
        public string Name, State, ReturnType;
        public int Pos;
        public HashSet<string> Flags = new HashSet<string>();
        public List<ScriptParam> Params = new List<ScriptParam>();
        public Dictionary<string, string> Locals = new Dictionary<string, string>();
        /// <summary>Token range of the body, excluding the braces. From == To if there is no body.</summary>
        public int From, To;
        public bool IsStateCode, HasBody;
        public ScriptClass Owner;

        public bool IsSimulated => Flags.Contains( "simulated" );
        public bool IsNative => Flags.Contains( "native" ) || Flags.Contains( "intrinsic" );
        public bool IsStatic => Flags.Contains( "static" );
        public bool IsEmpty => To <= From;
        public string Title => IsStateCode ? "the code of state " + State : Name;
    }

    public class ReplicatedName
    {
        public string Name;
        public int Pos;
        public Direction Direction;
        /// <summary>Lower case identifiers in the condition.</summary>
        public HashSet<string> Condition;
        /// <summary>True if the condition contains ! or ||.</summary>
        public bool IsComplex;
    }

    /// <summary>A single .uc file, or the decompiled source of a class.</summary>
    public class ScriptClass
    {
        public string Name = "", Parent, Path, Package, Source;
        /// <summary>Only set if the class declaration contains it, e.g. extends Engine.Pawn.</summary>
        public string ParentPackage;
        /// <summary>True if the class is native, i.e. C++ code might access it too.</summary>
        public bool IsNative => Tokens.TakeWhile( t => !t.Is( ";" ) ).Any( t => t.Is( "native" ) || t.Is( "intrinsic" ) );
        public int NamePos;
        public Token[] Tokens;
        public Dictionary<string, ScriptVar> Vars = new Dictionary<string, ScriptVar>();
        public List<ScriptFunction> Functions = new List<ScriptFunction>();
        public Dictionary<string, ReplicatedName> Replicated = new Dictionary<string, ReplicatedName>();
        public Dictionary<string, string> Defaults = new Dictionary<string, string>();
        /// <summary>Member variables for each struct declared in this class.</summary>
        public Dictionary<string, Dictionary<string, ScriptVar>> Structs = new Dictionary<string, Dictionary<string, ScriptVar>>();
        public HashSet<string> NamesUsed = new HashSet<string>();

        private static readonly HashSet<string> Modifiers = new HashSet<string>
        {
            "simulated", "static", "final", "native", "intrinsic", "private", "protected", "public", "latent", "iterator",
            "singular", "exec", "reliable", "unreliable", "server", "client", "auto", "noexport", "noexportheader", "virtual",
            "const", "k2call", "k2override", "k2pure", "dllimport", "coerce", "demorecording"
        };

        private static readonly HashSet<string> VarModifiers = new HashSet<string>
        {
            "config", "globalconfig", "localized", "native", "intrinsic", "const", "transient", "travel", "input", "export", "editinline",
            "editconst", "private", "protected", "public", "noexport", "editinlineuse", "editinlinenotify", "deprecated", "cache",
            "automated", "edfindable", "interp", "nontransactional", "repnotify", "duplicatetransient", "noimport", "notforconsole",
            "editoronly", "editconstarray", "databinding", "init", "crosslevelpassive", "crosslevelactive", "crosslevel", "archetype", "instanced",
            "optional", "out", "coerce", "skip", "editinlineonly", "allowabstract", "noclear", "repretry", "privatewrite", "protectedwrite"
        };

        public ScriptClass( string source, string path, string package )
        {
            Source = source;
            Path = path;
            Package = package;
            int end;
            Tokens = Tokenize( source, out end );
            foreach( var t in Tokens )
            {
                if( t.Kind == TokenKind.Word || t.Kind == TokenKind.Name )
                {
                    NamesUsed.Add( t.Text );
                }
            }
            _DefaultsPos = end;
            ReadDefaults( end );
            ReadClass();
        }

        /// <summary>Treat a single \r as a line break, just like most editors do.</summary>
        public int LineOf( int pos )
        {
            int line = 1;
            for( int i = 0; i < pos && i < Source.Length; ++i )
            {
                if( Source[i] == '\n' || Source[i] == '\r' && (i + 1 >= Source.Length || Source[i + 1] != '\n') )
                {
                    ++line;
                }
            }
            return line;
        }

        private static bool IsWord( char c ) => char.IsLetterOrDigit( c ) || c == '_';

        /// <summary>Tokenizes everything up to the defaultproperties, which have a different syntax.</summary>
        private static Token[] Tokenize( string s, out int end )
        {
            var tokens = new List<Token>( s.Length / 5 );
            int depth = 0;
            for( int i = 0; i < s.Length; )
            {
                char c = s[i];
                if( char.IsWhiteSpace( c ) || c == '\0' || c == '\uFEFF' )
                {
                    ++i;
                    continue;
                }

                if( c == '/' && i + 1 < s.Length && s[i + 1] == '/' )
                {
                    while( i < s.Length && s[i] != '\n' && s[i] != '\r' ) ++i;
                    continue;
                }

                if( c == '/' && i + 1 < s.Length && s[i + 1] == '*' )
                {
                    // UnrealScript supports nested comments
                    int nest = 0;
                    do
                    {
                        if( s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*' ) { ++nest; i += 2; }
                        else if( s[i] == '*' && i + 1 < s.Length && s[i + 1] == '/' ) { --nest; i += 2; }
                        else ++i;
                    } while( nest > 0 && i < s.Length );
                    continue;
                }

                // Skip #exec and other directives
                if( c == '#' )
                {
                    while( i < s.Length && s[i] != '\n' && s[i] != '\r' ) ++i;
                    continue;
                }

                int from = i;
                if( c == '"' || c == '\'' )
                {
                    for( ++i; i < s.Length && s[i] != c && s[i] != '\n' && s[i] != '\r'; ++i )
                    {
                        if( s[i] == '\\' ) ++i;
                    }
                    int to = Math.Min( i, s.Length );
                    i = Math.Min( i + 1, s.Length );
                    tokens.Add( new Token
                    {
                        Kind = c == '"' ? TokenKind.Text : TokenKind.Name, Pos = from, Length = i - from,
                        Text = s.Substring( from + 1, Math.Max( 0, to - from - 1 ) ).ToLowerInvariant()
                    } );
                    continue;
                }

                if( char.IsDigit( c ) || c == '.' && i + 1 < s.Length && char.IsDigit( s[i + 1] ) )
                {
                    while( i < s.Length && (IsWord( s[i] ) || s[i] == '.') ) ++i;
                    tokens.Add( new Token { Kind = TokenKind.Number, Pos = from, Length = i - from, Text = s.Substring( from, i - from ).ToLowerInvariant() } );
                    continue;
                }

                if( IsWord( c ) )
                {
                    while( i < s.Length && IsWord( s[i] ) ) ++i;
                    string word = string.Intern( s.Substring( from, i - from ).ToLowerInvariant() );
                    if( depth == 0 && word == "defaultproperties" )
                    {
                        end = from;
                        return tokens.ToArray();
                    }
                    tokens.Add( new Token { Kind = TokenKind.Word, Pos = from, Length = i - from, Text = word } );
                    continue;
                }

                if( c == '{' ) ++depth;
                if( c == '}' ) --depth;
                string two = i + 1 < s.Length ? s.Substring( i, 2 ) : "";
                switch( two )
                {
                    case "==": case "!=": case "<=": case ">=": case "&&": case "||": case "^^": case "++": case "--":
                    case "+=": case "-=": case "*=": case "/=": case "$=": case "@=": case "~=": case "**":
                        i += 2;
                        break;
                    default:
                        ++i;
                        break;
                }
                tokens.Add( new Token { Kind = TokenKind.Symbol, Pos = from, Length = i - from, Text = string.Intern( s.Substring( from, i - from ) ) } );
            }
            end = s.Length;
            return tokens.ToArray();
        }

        private void ReadDefaults( int from )
        {
            int objects = 0;
            // Comments in defaultproperties do not nest
            foreach( string raw in Regex.Replace( Source.Substring( from ), @"/\*.*?\*/", " ", RegexOptions.Singleline ).Split( '\n', '\r' ) )
            {
                string line = raw.Trim().ToLowerInvariant();
                if( line.StartsWith( "begin object" ) ) ++objects;
                else if( line.StartsWith( "end object" ) ) --objects;
                int eq = line.IndexOf( '=' );
                if( objects > 0 && eq > 0 ) ObjectDefaults.Add( line.Substring( eq + 1 ) );
                if( objects > 0 || eq <= 0 ) continue;
                // Emitters(0)=
                string key = line.Substring( 0, eq ).Split( '(', '[' )[0].Trim();
                string value = line.Substring( eq + 1 ).Split( new[] { "//" }, StringSplitOptions.None )[0].TrimEnd( ';', ',', '}', ' ', '\t', '\r' ).Trim();
                if( key.All( IsWord ) ) Defaults[key] = value;
            }
        }

        private readonly int _DefaultsPos;
        private string _Code;

        /// <summary>Source up to the defaultproperties, with comments, directives and string contents blanked. Offsets do not change.</summary>
        public string Code
        {
            get
            {
                if( _Code != null ) return _Code;
                var blank = new char[_DefaultsPos];
                for( int i = 0; i < blank.Length; ++i ) blank[i] = Source[i] == '\n' || Source[i] == '\r' ? Source[i] : ' ';
                foreach( var t in Tokens )
                {
                    if( t.Kind == TokenKind.Text || t.Kind == TokenKind.Name ) blank[t.Pos] = blank[Math.Min( t.Pos + t.Length, _DefaultsPos ) - 1] = Source[t.Pos];
                    else Source.CopyTo( t.Pos, blank, t.Pos, t.Length );
                }
                return _Code = new string( blank );
            }
        }

        public int BodyStart( ScriptFunction f ) => Tokens[f.From - 1].Pos + 1;
        public int BodyEnd( ScriptFunction f ) => Math.Max( BodyStart( f ), Tokens[Math.Min( f.To, Tokens.Length - 1 )].Pos );
        /// <summary>Returns the body of a function without its local declarations.</summary>
        public string BodyOf( ScriptFunction f ) => Code.Substring( BodyStart( f ), BodyEnd( f ) - BodyStart( f ) );

        private Declarations _Declared;

        public Declarations Declared
        {
            get
            {
                if( _Declared != null ) return _Declared;
                _Declared = new Declarations();
                foreach( var pair in Vars ) _Declared.Types[pair.Key] = pair.Value.EnumName ?? pair.Value.Type;
                for( int i = 0; i + 2 < Tokens.Length; ++i )
                {
                    if( Tokens[i].Is( "const" ) && Tokens[i + 2].Is( "=" ) ) _Declared.Consts.Add( Tokens[i + 1].Text );
                    if( Tokens[i].Is( "enum" ) && Tokens[i + 2].Is( "{" ) )
                    {
                        _Declared.Enums[Tokens[i + 1].Text] = new HashSet<string>( Tokens.Skip( i + 3 ).TakeWhile( x => !x.Is( "}" ) ).Where( x => x.Kind == TokenKind.Word ).Select( x => x.Text ) );
                    }
                }
                return _Declared;
            }
        }

        /// <summary>Returns the lines of the defaultproperties block and the line number of the first one. Strips comments.</summary>
        public IEnumerable<(int Pos, string Text)> DefaultLines()
        {
            int i = Source.IndexOf( '{', Math.Min( _DefaultsPos, Source.Length ) );
            if( i < 0 ) yield break;
            bool isComment = false;
            for( int depth = 1; ++i < Source.Length; )
            {
                int start = i;
                bool isText = false;
                var line = new System.Text.StringBuilder();
                for( ; i < Source.Length && Source[i] != '\n' && Source[i] != '\r'; ++i )
                {
                    char next = i + 1 < Source.Length ? Source[i + 1] : ' ', c = Source[i];
                    if( isComment )
                    {
                        if( c == '*' && next == '/' ) { isComment = false; ++i; line.Append( ' ' ); }
                        line.Append( ' ' );
                        continue;
                    }
                    if( c == '"' ) isText = !isText;
                    else if( !isText && c == '/' && next == '/' )
                    {
                        while( i + 1 < Source.Length && Source[i + 1] != '\n' && Source[i + 1] != '\r' ) ++i;
                        continue;
                    }
                    else if( !isText && c == '/' && next == '*' ) { isComment = true; ++i; line.Append( "  " ); continue; }
                    else if( !isText && c == '{' ) ++depth;
                    else if( !isText && c == '}' && --depth == 0 ) break;
                    line.Append( c );
                }
                yield return (start, line.ToString());
                if( depth == 0 ) yield break;
            }
        }

        private bool At( int i, string text ) => i < Tokens.Length && Tokens[i].Is( text );

        /// <summary>Returns the index of the bracket that closes the one at @i.</summary>
        public int Close( int i )
        {
            if( i >= Tokens.Length ) return Tokens.Length - 1;
            string open = Tokens[i].Text, close = open == "(" ? ")" : open == "[" ? "]" : open == "<" ? ">" : "}";
            int depth = 0;
            for( ; i < Tokens.Length; ++i )
            {
                if( Tokens[i].Is( open ) ) ++depth;
                else if( Tokens[i].Is( close ) && --depth == 0 ) return i;
            }
            return Tokens.Length - 1;
        }

        private int SkipTo( int i, string text )
        {
            while( i < Tokens.Length && !Tokens[i].Is( text ) )
            {
                i = Tokens[i].Is( "{" ) || Tokens[i].Is( "(" ) ? Close( i ) + 1 : i + 1;
            }
            return i;
        }

        private void ReadClass()
        {
            for( int i = 0; i < Tokens.Length; )
            {
                var t = Tokens[i];
                if( Name == "" && (t.Is( "class" ) || t.Is( "interface" )) && i + 1 < Tokens.Length )
                {
                    Name = Tokens[i + 1].Text;
                    NamePos = Tokens[i + 1].Pos;
                    int end = SkipTo( i, ";" );
                    for( int k = i + 2; k < end - 1; ++k )
                    {
                        if( !Tokens[k].Is( "extends" ) && !Tokens[k].Is( "expands" ) ) continue;
                        bool hasPackage = At( k + 2, "." ) && k + 3 < end;
                        Parent = Tokens[hasPackage ? k + 3 : k + 1].Text;
                        if( hasPackage ) ParentPackage = Tokens[k + 1].Text;
                        break;
                    }
                    i = end + 1;
                }
                else if( t.Is( "var" ) ) i = ReadVar( i + 1, Vars );
                else if( t.Is( "const" ) ) i = SkipTo( i, ";" ) + 1;
                else if( t.Is( "struct" ) )
                {
                    i = SkipStruct( i );
                }
                else if( t.Is( "enum" ) || t.Is( "cpptext" ) || t.Is( "structcpptext" ) )
                {
                    while( i < Tokens.Length && !Tokens[i].Is( "{" ) ) ++i;
                    i = i < Tokens.Length ? Close( i ) + 1 : i;
                }
                else if( t.Is( "replication" ) && At( i + 1, "{" ) )
                {
                    int end = Close( i + 1 );
                    ReadReplication( i + 2, end );
                    i = end + 1;
                }
                else if( t.Kind == TokenKind.Word ) i = ReadMember( i, null, false );
                else ++i;
            }
        }

        private int SkipStruct( int i )
        {
            int brace = i;
            while( brace < Tokens.Length && !Tokens[brace].Is( "{" ) ) ++brace;
            if( brace >= Tokens.Length ) return brace;
            var vars = new Dictionary<string, ScriptVar>();
            for( int k = i + 1; k < brace; ++k )
            {
                if( Tokens[k].Is( "extends" ) || Tokens[k].Is( "expands" ) || k == brace - 1 )
                {
                    Structs[Tokens[Tokens[k].Is( "extends" ) || Tokens[k].Is( "expands" ) ? k - 1 : k].Text] = vars;
                    break;
                }
            }
            int end = Close( brace );
            for( int k = brace + 1; k < end; ) k = Tokens[k].Is( "var" ) ? ReadVar( k + 1, vars ) : k + 1;
            return end + 1;
        }

        /// <summary>Parses a type such as class&lt;Actor&gt;, array&lt;int&gt; or Engine.Actor.</summary>
        private string ReadType( ref int i, out bool isDynamicArray )
        {
            isDynamicArray = false;
            if( i >= Tokens.Length ) return "";
            string type = Tokens[i++].Text;
            if( At( i, "<" ) )
            {
                int end = Close( i );
                if( type == "array" )
                {
                    isDynamicArray = true;
                    ++i;
                    bool nested;
                    while( i < end && VarModifiers.Contains( Tokens[i].Text ) ) ++i;
                    type = ReadType( ref i, out nested );
                }
                else
                {
                    type = type + "<" + string.Concat( Tokens.Skip( i + 1 ).Take( end - i - 1 ).Select( x => x.Text ) ) + ">";
                }
                i = end + 1;
            }
            else if( At( i, "." ) && i + 1 < Tokens.Length )
            {
                type = Tokens[i + 1].Text;
                i += 2;
            }
            return type;
        }

        private int ReadVar( int i, Dictionary<string, ScriptVar> vars )
        {
            int end = SkipTo( i, ";" );
            var flags = new HashSet<string>();
            if( At( i, "(" ) )
            {
                flags.Add( "editable" );
                i = Close( i ) + 1;
            }
            while( i < end && VarModifiers.Contains( Tokens[i].Text ) )
            {
                flags.Add( Tokens[i++].Text );
                if( At( i, "{" ) || At( i, "(" ) ) i = Close( i ) + 1;
            }

            string type, enumName = null;
            bool isArray = false;
            if( At( i, "enum" ) )
            {
                type = "byte";
                if( i + 1 < end ) enumName = Tokens[i + 1].Text;
                while( i < end && !Tokens[i].Is( "{" ) ) ++i;
                i = Close( i ) + 1;
            }
            else if( At( i, "struct" ) )
            {
                i = SkipStruct( i );
                type = "struct";
            }
            else type = ReadType( ref i, out isArray );

            for( ; i < end; ++i )
            {
                var t = Tokens[i];
                if( t.Is( "[" ) || t.Is( "<" ) || t.Is( "{" ) ) { i = Close( i ); continue; }
                if( t.Kind == TokenKind.Word )
                {
                    vars[t.Text] = new ScriptVar { Name = Source.Substring( t.Pos, t.Length ), Type = type, EnumName = enumName, Pos = t.Pos, IsDynamicArray = isArray, Flags = flags, Owner = this };
                }
            }
            return end + 1;
        }

        private void ReadReplication( int i, int end )
        {
            while( i < end )
            {
                if( !Tokens[i].Is( "if" ) || !At( i + 1, "(" ) ) { ++i; continue; }
                int close = Close( i + 1 );
                // Evaluate Role and NetMode the same way as in functions
                var condition = new SideReader( this, new Sides[Tokens.Length] ).Condition( i + 2, close, Sides.Both );
                var direction = condition.True == Sides.Nowhere ? Direction.Unknown
                    : (condition.True & Sides.Server) == 0 ? Direction.ToServer
                    : (condition.True & Sides.Client) == 0 ? Direction.ToClient : Direction.Unknown;
                var words = new HashSet<string>( Tokens.Skip( i + 2 ).Take( close - i - 2 ).Where( x => x.Kind == TokenKind.Word ).Select( x => x.Text ) );
                bool isComplex = Tokens.Skip( i + 2 ).Take( close - i - 2 ).Any( x => x.Is( "!" ) || x.Is( "||" ) );
                for( i = close + 1; i < end && !Tokens[i].Is( ";" ); ++i )
                {
                    if( Tokens[i].Kind != TokenKind.Word ) continue;
                    Replicated[Tokens[i].Text] = new ReplicatedName { Name = Source.Substring( Tokens[i].Pos, Tokens[i].Length ), Pos = Tokens[i].Pos, Direction = direction, Condition = words, IsComplex = isComplex };
                }
            }
        }

        public readonly Dictionary<string, string> StateParents = new Dictionary<string, string>();
        /// <summary>Parses the values in Begin Object blocks.</summary>
        public readonly List<string> ObjectDefaults = new List<string>();
        public readonly HashSet<string> AutoStates = new HashSet<string>();

        /// <summary>Parses a function or state, including its modifiers.</summary>
        private int ReadMember( int i, string state, bool simulatedState )
        {
            int start = i;
            var flags = new HashSet<string>();
            while( i < Tokens.Length && Modifiers.Contains( Tokens[i].Text ) )
            {
                flags.Add( Tokens[i++].Text );
                if( At( i, "(" ) ) i = Close( i ) + 1;
            }
            if( i >= Tokens.Length ) return i;

            if( Tokens[i].Is( "state" ) && state == null )
            {
                ++i;
                if( At( i, "(" ) ) i = Close( i ) + 1;
                if( i >= Tokens.Length ) return i;
                string name = Source.Substring( Tokens[i].Pos, Tokens[i].Length );
                int pos = Tokens[i].Pos;
                while( i < Tokens.Length && !Tokens[i].Is( "{" ) && !Tokens[i].Is( ";" ) ) ++i;
                if( !At( i, "{" ) ) return i + 1;
                if( Tokens[i - 2].Is( "extends" ) || Tokens[i - 2].Is( "expands" ) ) StateParents[name.ToLowerInvariant()] = Tokens[i - 1].Text;
                if( flags.Contains( "auto" ) ) AutoStates.Add( name.ToLowerInvariant() );
                int end = Close( i );
                ReadState( i + 1, end, name, pos, flags );
                return end + 1;
            }

            bool isOperator = Tokens[i].Is( "operator" ) || Tokens[i].Is( "preoperator" ) || Tokens[i].Is( "postoperator" );
            if( isOperator )
            {
                while( i < Tokens.Length && !Tokens[i].Is( ";" ) && !Tokens[i].Is( "{" ) ) ++i;
                return At( i, "{" ) ? Close( i ) + 1 : i + 1;
            }

            if( !Tokens[i].Is( "function" ) && !Tokens[i].Is( "event" ) && !Tokens[i].Is( "delegate" ) ) return start + 1;
            if( !Tokens[i].Is( "function" ) ) flags.Add( Tokens[i].Text );
            ++i;
            // UE3 also allows modifiers after the keyword
            while( i < Tokens.Length && Modifiers.Contains( Tokens[i].Text ) ) flags.Add( Tokens[i++].Text );
            int open = i;
            while( open < Tokens.Length && !Tokens[open].Is( "(" ) && !Tokens[open].Is( ";" ) && !Tokens[open].Is( "{" ) ) ++open;
            if( !At( open, "(" ) || open == i ) return open + 1;

            var nameToken = Tokens[open - 1];
            var f = new ScriptFunction { Name = Source.Substring( nameToken.Pos, nameToken.Length ), Pos = nameToken.Pos, State = state, Flags = flags, Owner = this };
            bool isArray;
            if( open - 1 > i ) f.ReturnType = ReadType( ref i, out isArray );

            int paramEnd = Close( open );
            for( int k = open + 1; k < paramEnd; )
            {
                bool isOut = false;
                while( k < paramEnd && VarModifiers.Contains( Tokens[k].Text ) ) isOut |= Tokens[k++].Is( "out" );
                string type = ReadType( ref k, out isArray );
                if( k < paramEnd )
                {
                    f.Params.Add( new ScriptParam { Name = Tokens[k].Text, Type = type, IsOut = isOut, IsDynamicArray = isArray, IsStaticArray = At( k + 1, "[" ) } );
                    f.Locals[Tokens[k].Text] = type;
                }
                while( k < paramEnd && !Tokens[k].Is( "," ) ) k = Tokens[k].Is( "(" ) ? Close( k ) + 1 : k + 1;
                ++k;
            }

            i = paramEnd + 1;
            while( i < Tokens.Length && !Tokens[i].Is( "{" ) && !Tokens[i].Is( ";" ) ) ++i;
            Functions.Add( f );
            if( !At( i, "{" ) ) return i + 1;
            f.HasBody = true;
            f.From = i + 1;
            f.To = Close( i );
            for( int k = f.From; k < f.To; ++k )
            {
                if( !Tokens[k].Is( "local" ) ) continue;
                int stop = SkipTo( k, ";" );
                ++k;
                string type = ReadType( ref k, out isArray );
                for( ; k < stop; ++k )
                {
                    if( Tokens[k].Is( "[" ) ) k = Close( k );
                    else if( Tokens[k].Kind == TokenKind.Word ) f.Locals[Tokens[k].Text] = type;
                }
                f.From = Math.Max( f.From, Math.Min( stop + 1, f.To ) );
            }
            return f.To + 1;
        }

        private void ReadState( int i, int end, string name, int pos, HashSet<string> flags )
        {
            while( i < end )
            {
                if( Tokens[i].Is( ";" ) ) { ++i; continue; }
                if( Tokens[i].Is( "ignores" ) ) { i = SkipTo( i, ";" ) + 1; continue; }
                int next = i;
                if( Tokens[i].Kind == TokenKind.Word && !At( i + 1, ":" ) ) next = ReadMember( i, name, false );
                if( next > i + 1 ) { i = next; continue; }
                break;
            }
            if( i < end )
            {
                Functions.Add( new ScriptFunction { Name = name, State = name, Pos = pos, Flags = flags, From = i, To = end, IsStateCode = true, Owner = this } );
            }
        }
    }
}
