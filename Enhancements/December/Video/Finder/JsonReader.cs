using System;using System.Collections.Generic;using System.Globalization;using System.Text;
namespace EnhancedZune.VideoInfo {
 internal sealed class VideoInfoJson {
  readonly string text;int at;VideoInfoJson(string s){text=s;}
  internal static object Parse(string text){if(text==null||text.Length>4194304)throw new FormatException("TVmaze response is too large.");VideoInfoJson p=new VideoInfoJson(text);object result=p.Value(0);p.White();if(p.at!=text.Length)throw new FormatException("Unexpected JSON data.");return result;}
  void White(){while(at<text.Length&&(text[at]==' '||text[at]=='\r'||text[at]=='\n'||text[at]=='\t'))at++;}
  bool Take(char c){White();if(at<text.Length&&text[at]==c){at++;return true;}return false;}
  void Need(char c){if(!Take(c))throw new FormatException("Invalid TVmaze JSON.");}
  object Value(int depth){if(depth>40)throw new FormatException("JSON is too deeply nested.");White();if(at==text.Length)throw new FormatException("Incomplete JSON.");char c=text[at];
   if(c=='"')return String();if(c=='{'){at++;Dictionary<string,object> d=new Dictionary<string,object>(StringComparer.Ordinal);if(Take('}'))return d;do{White();string k=String();Need(':');if(d.ContainsKey(k))throw new FormatException("Duplicate JSON property.");d.Add(k,Value(depth+1));}while(Take(','));Need('}');return d;}
   if(c=='['){at++;List<object> l=new List<object>();if(Take(']'))return l;do{if(l.Count>=50000)throw new FormatException("JSON list is too large.");l.Add(Value(depth+1));}while(Take(','));Need(']');return l;}
   if(c=='t'){Literal("true");return true;}if(c=='f'){Literal("false");return false;}if(c=='n'){Literal("null");return null;}
   int start=at;if(text[at]=='-')at++;if(at>=text.Length)throw new FormatException();if(text[at]=='0')at++;else{if(text[at]<'1'||text[at]>'9')throw new FormatException();while(at<text.Length&&Char.IsDigit(text[at])&&text[at]<128)at++;}
   if(at<text.Length&&text[at]=='.'){at++;int n=at;while(at<text.Length&&text[at]>='0'&&text[at]<='9')at++;if(n==at)throw new FormatException();}
   if(at<text.Length&&(text[at]=='e'||text[at]=='E')){at++;if(at<text.Length&&(text[at]=='+'||text[at]=='-'))at++;int n=at;while(at<text.Length&&text[at]>='0'&&text[at]<='9')at++;if(n==at)throw new FormatException();}
   double number;if(!Double.TryParse(text.Substring(start,at-start),NumberStyles.Float,CultureInfo.InvariantCulture,out number)||Double.IsInfinity(number)||Double.IsNaN(number))throw new FormatException();return number;
  }
  void Literal(string word){if(at+word.Length>text.Length||System.String.CompareOrdinal(text,at,word,0,word.Length)!=0)throw new FormatException();at+=word.Length;}
  string String(){if(at>=text.Length||text[at++]!='"')throw new FormatException();StringBuilder b=new StringBuilder();while(at<text.Length){char c=text[at++];if(c=='"')return b.ToString();if(c<32)throw new FormatException();if(c!='\\'){b.Append(c);continue;}if(at>=text.Length)throw new FormatException();c=text[at++];switch(c){case '"':case '\\':case '/':b.Append(c);break;case 'b':b.Append('\b');break;case 'f':b.Append('\f');break;case 'n':b.Append('\n');break;case 'r':b.Append('\r');break;case 't':b.Append('\t');break;case 'u':if(at+4>text.Length)throw new FormatException();int v;if(!Int32.TryParse(text.Substring(at,4),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out v))throw new FormatException();b.Append((char)v);at+=4;break;default:throw new FormatException();}if(b.Length>1048576)throw new FormatException();}throw new FormatException("Incomplete JSON string.");}
 }
}
