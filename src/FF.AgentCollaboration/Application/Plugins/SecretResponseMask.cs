using System.Buffers;
using System.Globalization;
using System.Text;

namespace FF.AgentCollaboration.Application;

internal sealed class SecretResponseMask(string[] secrets,string[] leaseTargets)
{
    internal const string Hidden="[已隐藏]";
    private const int MaxEscapeLayers=64;

    internal bool MatchesNumber(string value) => secrets.Contains(value,StringComparer.Ordinal) ||
        leaseTargets.Contains(value,StringComparer.OrdinalIgnoreCase);

    internal string Text(string text)
    {
        int[]? matchEnds=null;
        if(!Inspect(text.AsSpan(),null)) return Hidden;
        if(text.Contains('\\'))
        {
            char[] decoded=text.ToCharArray();
            int[] offsets=Enumerable.Range(0,text.Length+1).ToArray();
            int length=text.Length;
            // Inspect each escaped layer while keeping offsets into the original text. Match embedded
            // JSON as well as bare escaped values, without reserializing unrelated text.
            for(int layer=0;layer<=MaxEscapeLayers;layer++)
            {
                int nextLength=DecodeLayer(decoded,offsets,length);
                if(nextLength==length) break;
                if(layer==MaxEscapeLayers) return Hidden;
                length=nextLength;
                if(!Inspect(decoded.AsSpan(0,length),offsets)) return Hidden;
            }
        }
        if(matchEnds==null) return text;

        var result=new StringBuilder(text.Length);
        int copied=0;
        for(int index=0;index<text.Length;)
        {
            int end=matchEnds[index];
            if(end==0) { index++; continue; }
            result.Append(text,copied,index-copied).Append(Hidden);
            while(++index<end) end=Math.Max(end,matchEnds[index]);
            copied=end;
        }
        return result.Append(text,copied,text.Length-copied).ToString();

        bool Inspect(ReadOnlySpan<char> content,int[]? offsets)
        {
            FindMatches(content,offsets,secrets,StringComparison.Ordinal);
            if(leaseTargets.Length==0) return true;
            FindMatches(content,offsets,leaseTargets,StringComparison.OrdinalIgnoreCase);
            if(!content.Contains('%')) return true;

            // Normalize URL escapes only for lease paths. Using source offsets lets us hide the
            // entire URI in the original payload without changing neighboring escaped JSON.
            char[] decoded=content.ToArray();
            int[] urlOffsets=offsets==null ? Enumerable.Range(0,content.Length+1).ToArray() : offsets[..(content.Length+1)];
            int length=content.Length;
            for(int layer=0;layer<=MaxEscapeLayers;layer++)
            {
                int nextLength=DecodeUrlLayer(decoded,urlOffsets,length);
                if(nextLength==length) return true;
                if(layer==MaxEscapeLayers) return false;
                length=nextLength;
                FindMatches(decoded.AsSpan(0,length),urlOffsets,leaseTargets,StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        void FindMatches(ReadOnlySpan<char> content,int[]? offsets,string[] targets,StringComparison comparison)
        {
            foreach(string secret in targets)
            {
                int cursor=0;
                while(cursor<=content.Length-secret.Length)
                {
                    int index=content[cursor..].IndexOf(secret.AsSpan(),comparison);
                    if(index<0) break;
                    int start=cursor+index,end=start+secret.Length;
                    int originalStart=offsets?[start]??start,originalEnd=offsets?[end]??end;
                    matchEnds??=new int[text.Length];
                    matchEnds[originalStart]=Math.Max(matchEnds[originalStart],originalEnd);
                    cursor=start+1;
                }
            }
        }
    }

    private static int DecodeUrlLayer(char[] text,int[] offsets,int length)
    {
        Span<byte> bytes=stackalloc byte[4];
        int target=0;
        for(int source=0;source<length;)
        {
            int start=source;
            int count=0;
            while(count<bytes.Length && source+2<length && text[source]=='%' &&
                byte.TryParse(text.AsSpan(source+1,2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out bytes[count]))
            {
                count++;
                source+=3;
            }
            int originalStart=offsets[start];
            if(count!=0 && Rune.DecodeFromUtf8(bytes[..count],out Rune rune,out int consumed)==OperationStatus.Done)
            {
                int written=rune.EncodeToUtf16(text.AsSpan(target));
                offsets.AsSpan(target,written).Fill(originalStart);
                target+=written;
                source=start+3*consumed;
            }
            else
            {
                text[target]=text[start];
                offsets[target++]=originalStart;
                source=start+1;
            }
        }
        offsets[target]=offsets[length];
        return target;
    }

    private static int DecodeLayer(char[] text,int[] offsets,int length)
    {
        int target=0;
        for(int source=0;source<length;)
        {
            int start=source++;
            char value=text[start];
            if(value=='\\' && source<length)
            {
                char escape=text[source];
                char simple=escape switch
                {
                    '"' or '\\' or '/' => escape,
                    'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t',
                    _ => '\0'
                };
                if(simple!='\0') { value=simple; source++; }
                else if(escape=='u' && length-source>=5 && ushort.TryParse(text.AsSpan(source+1,4),
                    NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ushort code))
                {
                    value=(char)code;
                    source+=5;
                }
            }
            text[target]=value;
            offsets[target++]=offsets[start];
        }
        offsets[target]=offsets[length];
        return target;
    }
}
