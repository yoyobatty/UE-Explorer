using System;
using System.Collections.Generic;

namespace UEExplorer
{
    public static class TextSearchHelpers
    {
        public class FindResult
        {
            public int TextIndex;
            public int TextLine;
            public int TextColumn;

            public override string ToString()
            {
                return String.Format( "({0}, {1})", TextLine, TextColumn );
            }
        };

        public class DocumentResult
        {
            public Object Document;
            public List<FindResult> Results;

            public override string ToString()
            {
                return Document.ToString();
            }
        };

        public static List<FindResult> FindText( string text, string keyword )
        {
            var results = new List<FindResult>();

            if( keyword.Length == 0 )
            {
                return results;
            }

            var currentLine = 1;
            var lineStart = 0;
            var position = 0;
            for( int index = text.IndexOf( keyword, StringComparison.OrdinalIgnoreCase );
                index != -1;
                index = text.IndexOf( keyword, index + 1, StringComparison.OrdinalIgnoreCase ) )
            {
                for( ; position < index; ++ position )
                {
                    if( text[position] == '\n' )
                    {
                        ++ currentLine;
                        lineStart = position + 1;
                    }
                }

                results.Add( new FindResult
                {
                    TextIndex = index,
                    TextLine = currentLine,
                    TextColumn = index - lineStart + 1
                } );
            }
            return results;
        }
    }
}
