// 部分解析の確かめ（SPEC 8.6）。tools/parse-fuzz.sh から動かす。
//
// 編集画面（MarkdownView）は、打った段落だけを Markdig で解析し直して、文書全体の解析結果に継ぎ足す（Markdown/IncrementalParser.cs）。
// 守るべき約束は「継ぎ足した結果が、全体を解析し直した結果と必ず同じ」こと。Markdown は離れた行どうしが影響し合う
// （リンクの定義・空行をまたぐ HTML・段落を割り込めない箇条書きなど）ので、例を試すだけでは取りこぼす。
// そこで、名前を付けた例（Case・LCase）を試したあと、文書をでたらめに書き換えては両者を比べることを何十万回も繰り返す。
//
// 解析（Tsuzuri/Markdown/）も、継ぎ足しの判断（IncrementalParser）も、本体のコードをそのままコンパイルして動かす
// （2026-12-18。前は、継ぎ足しの判断が MarkdownView の中にあって持ってこられず、ここに写しを置いていた。写しと本体が食い違うと、試験が通っても本体を確かめたことにならなかった）。
// ここにあるのは、行の並びを文書として見せる部品（Doc）と、編集を本体に届く形に直す所だけ。
//
//   引数: [でたらめに書き換える回数（既定 3000）] [確かめる .md ファイル（省略可。その文書の中で1文字打つのを500回試す）]
//   食い違いが1つでもあれば終了コード 1。
using System; using System.Collections.Generic; using System.Linq; using System.Text; using Tsuzuri.Markdown;
class P {
  static DocumentModel Full(List<string> lines){ var t=string.Join("\n",lines); var offs=new List<int>(); int o=0; foreach(var l in lines){offs.Add(o);o+=l.Length+1;} return MarkdownParser.Parse(t,lines,offs); }
  static bool BlankT(string s){ foreach(var c in s) if(c!=' '&&c!='\t') return false; return true; }
  // 本体の部分解析（Tsuzuri/Markdown/IncrementalParser.cs）に、行の並びを文書として見せる（改行は \n。行は 1 から）。
  sealed class Doc : ILineText {
    readonly List<string> lines; readonly List<int> offs=new List<int>(); readonly string text;
    public Doc(List<string> l){ lines=l; int o=0; foreach(var x in l){ offs.Add(o); o+=x.Length+1; } text=string.Join("\n",l); }
    public int LineCount { get { return lines.Count; } }
    public int TextLength { get { return text.Length; } }
    public string LineText(int number){ return lines[number-1]; }
    public int LineOffset(int number){ return offs[number-1]; }
    public int LineAt(int offset){ int lo=0,hi=offs.Count-1; while(lo<hi){ int m=(lo+hi+1)/2; if(offs[m]<=offset) lo=m; else hi=m-1; } return lo+1; }
    public string Text(int offset,int length){ return text.Substring(offset,length); }
  }
  // 編集面（MarkdownView.OnDocumentChanged）と同じ見分け: 消した・足した文字に改行があれば、行をまたぐ書き換え。
  static bool Spans(string removed,string inserted){ return removed.IndexOfAny(new[]{'\r','\n'})>=0 || inserted.IndexOfAny(new[]{'\r','\n'})>=0; }
  static bool Real(ref DocumentModel model, List<string> lines, int off, string removed, string inserted){
    int from,to; bool depths,shifted;
    var ok=IncrementalParser.TryPatch(ref model,new Doc(lines),off,removed,inserted,Spans(removed,inserted),out from,out to,out depths,out shifted);
    if(ok){ if(shifted) linePatches++; else if(depths) shapeCount++; }
    return ok;
  }
  // 同じ行の中の編集（行 line を oldLine から今の文字に書き換えた）。編集面に届く形（位置・消した文字・足した文字）に直して、本体に渡す。
  static bool Patch(ref DocumentModel model, List<string> lines, int line, string oldLine){
    var now=lines[line]; int pre=0; while(pre<now.Length&&pre<oldLine.Length&&now[pre]==oldLine[pre]) pre++;
    int suf=0; while(suf<now.Length-pre&&suf<oldLine.Length-pre&&now[now.Length-1-suf]==oldLine[oldLine.Length-1-suf]) suf++;
    int off=0; for(int i=0;i<line;i++) off+=lines[i].Length+1;
    return Real(ref model,lines,off+pre,oldLine.Substring(pre,oldLine.Length-pre-suf),now.Substring(pre,now.Length-pre-suf));
  }
  static int LineOf2(List<string> ls,int off){ int o=0; for(int i=0;i<ls.Count;i++){ if(off<=o+ls[i].Length) return i; o+=ls[i].Length+1;} return ls.Count-1; }
  static int linePatches=0;
  // 改行を足した・消した編集（off の位置で removed を消して inserted を足した。lines は書き換えたあと）。改行が無ければ、本体は同じ行の中の編集として扱う。
  static bool PatchLines(ref DocumentModel model, List<string> lines, int off, string removed, string inserted){
    return Real(ref model,lines,off,removed,inserted);
  }
  static int lcase=0;
  static void LCase(string name,string[] doc,int off,int remLen,string ins){
    var text=string.Join("\n",doc); var lines=doc.ToList(); var model=Full(lines);
    var removed=text.Substring(off,remLen); var nt=text.Substring(0,off)+ins+text.Substring(off+remLen); var nlines=nt.Split('\n').ToList();
    var ok=PatchLines(ref model,nlines,off,removed,ins); var full=Full(nlines); int d=ok?Diff(model,full):-1;
    Console.WriteLine((d!=-1?"BAD  ":"ok   ")+(ok?"patched ":"full    ")+name+(d!=-1?" line "+d:"")); if(d!=-1) lcase++;
  }
  static int shapeCount=0;
  static string Sig(LineInfo l, InlineScan s){ var sb=new StringBuilder(); sb.Append(l.Kind).Append('|').Append(l.Level).Append('|').Append(l.Depth).Append('|').Append(l.Marker).Append('|').Append(l.Content).Append('|').Append(l.IsChecked).Append('|').Append(l.ContinuesHeading);
    foreach(var x in s.Spans) sb.Append(';').Append(x.Start).Append(',').Append(x.Length).Append(',').Append(x.Kind);
    foreach(var x in s.Links) sb.Append(';').Append(x.Start).Append(',').Append(x.Length).Append(',').Append(x.Target).Append(',').Append(x.IsImage);
    return sb.ToString(); }
  static int Diff(DocumentModel a, DocumentModel b){ if(a.Fragile!=b.Fragile) return -2; if(string.Join(",",a.HtmlRanges)!=string.Join(",",b.HtmlRanges)) return -4; if(a.MaxDepth!=b.MaxDepth) return -3; for(int i=0;i<a.Lines.Length;i++) if(Sig(a.Lines[i],a.Inlines[i])!=Sig(b.Lines[i],b.Inlines[i])) return i; return -1; }
  static int caseBad=0;
  static void Case(string name, string[] doc, int ln, string newText){
    var lines=doc.ToList(); var model=Full(lines); var old=lines[ln]; lines[ln]=newText;
    if(old.Contains('\n')||newText.Contains('\n')) return;
    var ok=Patch(ref model,lines,ln,old); var full=Full(lines); int d=ok?Diff(model,full):-1;
    Console.WriteLine((d!=-1?"BAD  ":"ok   ")+(ok?"patched ":"full    ")+name+(d!=-1?" line "+d:""));
    if(d!=-1) caseBad++;
  }
  static int Main(string[] args){
    int rounds=args.Length>0?int.Parse(args[0]):3000;
    var logmd=args.Length>1?args[1]:null;
    if(logmd!=null){ var ls=System.IO.File.ReadAllText(logmd).Replace("\r\n","\n").Split('\n').ToList(); var m=Full(ls); Console.WriteLine("lines="+ls.Count+" fragile="+m.Fragile+" htmlRanges="+m.HtmlRanges.Count);
      var r=new Random(3); int ok=0,ng=0,bd=0; for(int k=0;k<500;k++){ int ln=r.Next(ls.Count); if(BlankT(ls[ln])) continue; var old=ls[ln]; ls[ln]=old+"テ"; if(Patch(ref m,ls,ln,old)) ok++; else { ng++; m=Full(ls);} var f=Full(ls); if(Diff(m,f)!=-1){bd++; m=f;} }
      Console.WriteLine("patched="+ok+" full="+ng+" bad="+bd); if(bd>0) return 1; }
    Case("fence in item dedent close", new[]{"- a","","  ```","  code","  ```","","para","","# H"}, 4, " ```");
    Case("fence in item dedent close0", new[]{"- a","","  ```","  code","  ```","","para","","# H"}, 4, "```");
    Case("item fence open dedent", new[]{"- a","","  ```","  code","  ```","","# H"}, 2, " ```");
    Case("indented code in item becomes", new[]{"- a","","      ```","      x","      ```","","# H"}, 0, " - a");
    Case("linkdef added", new[]{"para","","[a]: /x"}, 2, "[a]: /xy");
    Case("linkdef new", new[]{"para [a]","","xa"}, 2, "[a]: /x");
    Case("footnote def", new[]{"para [^1]","","[^1]: x"}, 2, "[^1]: xy");
    Case("html", new[]{"<div>","","x"}, 2, "xy");
    Case("ideo space emph", new[]{"*abc","　","def*"}, 0, "abc");
    Case("ideo space code", new[]{"`abc","　","def`"}, 2, "def");
    Case("ideo setext", new[]{"abc","　","def","==="}, 2, "dex");
    Case("ideo list lazy", new[]{"- a","　","    x"}, 0, "- ab");
    Case("nbsp line", new[]{"*abc"," ","def*"}, 2, "def");
    Case("list indent ->heading", new[]{"- a","","      # Title"}, 0, " - a");
    Case("ordered 1->10", new[]{"1. a","","       # Title"}, 0, "10. a");
    Case("ordered 10->1", new[]{"10. a","","       # Title"}, 0, "1. a");
    Case("list code->para", new[]{"- a","","      *x*"}, 0, " - a");
    Case("fence blank inside", new[]{"```","a","","    b","```"}, 3, "    bc");
    Case("emph in item", new[]{"- a *b","","  c*"}, 0, "- a b");
    Case("tab marker", new[]{"-\ta","","      # T"}, 0, "- \ta");
    Case("dedent continuation", new[]{"- a","","  p1","","      code"}, 2, "p1");
    Case("para->h1", new[]{"# A","","text","","more","","## B","x"}, 2, "# text");
    Case("h2->para", new[]{"# A","","## t","","more"}, 2, "t");
    Case("para->h in list run", new[]{"- a","b","","    x"}, 1, "# b");
    Case("setext para", new[]{"a","---","","x"}, 0, "# a");
    Case("heading in quote", new[]{"> a","","x"}, 0, "> # a");
    Case("para->h breaks lazy", new[]{"- a","b","","  c"}, 1, "# b");
    Case("type into blank between paras", new[]{"a","","b"}, 1, "日本語");
    Case("type into blank after heading", new[]{"# H","","b","","## I","c"}, 1, "本文");
    Case("type into blank before indented", new[]{"- a","","","    x"}, 1, "y");
    Case("type into blank before list cont", new[]{"- a","","","  cont","","    four"}, 2, "y");
    Case("clear para line", new[]{"a","b","c","","    d"}, 1, "");
    Case("blank to ideo", new[]{"- a","  b","","      x"}, 2, "　");
    Console.WriteLine("case bad="+caseBad);
    LCase("enter mid para", new[]{"# H","","abcdef","ghi","","## I","x"}, 7, 0, "\n");
    LCase("enter end heading", new[]{"# H","text","","## I","x"}, 3, 0, "\n");
    LCase("enter blank after heading", new[]{"# H","text","","## I","x"}, 3, 0, "\n\n");
    LCase("backspace join", new[]{"# H","","text","more","","## I"}, 9, 1, "");
    LCase("backspace remove blank", new[]{"# H","","text","","more","","## I"}, 9, 1, "");
    LCase("join heading into para", new[]{"para","# H","x"}, 4, 1, "");
    LCase("enter before list", new[]{"a","- b","","  c"}, 1, 0, "\n");
    LCase("remove blank before indented", new[]{"- a","","x","","    y"}, 4, 2, "");
    LCase("enter setext", new[]{"abc---","","x"}, 3, 0, "\n");
    LCase("enter table", new[]{"|a|b||---|---|","","x"}, 5, 0, "\n");
    LCase("enter fence", new[]{"text```","","x"}, 4, 0, "\n");
    LCase("linkdef at block end", new[]{"## 節","","- 項目1"}, 2, 0, "\n[a]: /x ");
    LCase("delete blank merges list", new[]{"- a","","p","","- b"}, 4, 3, "");
    Console.WriteLine("line case bad="+lcase);

    var seed=new[]{
     "# 見出し","","本文 **強い** と *斜め* と `code` と [リンク](a.md#x)。","続きの行 ~~消し~~","　","全角空白の後の行 *x*","","## 節","","- 項目1","- 項目2 **太**","  - 入れ子","    - さらに","","  続きの段落（リスト内）","","      深い字下げ # 見出しもどき","","1. 番号","2) 番号2","","       # Title","","10. 十","","- [ ] タスク","- [x] 済み","","> 引用 *a*","> 続き","","```","コード *not*","","まだコード","```","","- a","","  ```","  code","  ```","","| a | b |","|---|---|","| 1 | 2 |","","段落","===","","段落2","---","","    インデントコード","","![画像](<a b.png>)","","### 小","テキスト<http://example.com> と http://x.com","","* 星リスト","+ プラス",""," 先頭空白の段落","","***","","<script>","x = 1;","","y","</script>","","<!-- メモ","","d -->","","<a href=\"x\">リンク</a>","","<div>","a","</div>","","段落の後","<a href=\"y\">b</a>","",
    };
    var original=new List<string>(); for(int k=0;k<40;k++) original.AddRange(seed);
    var rnd=new Random(11);
    var chars="ab *_`#->|[]()!~\\:1.x0\t　 <".ToCharArray();
    int patched=0, fallback=0, bad=0;
    for(int round=0; round<rounds; round++){
      var lines=new List<string>(original); var model=Full(lines);
      for(int step=0; step<15; step++){   // 継ぎ足した結果を次の編集に持ち越す（食い違いが溜まるかも見る）
        if(rnd.Next(3)==0){
          var text=string.Join("\n",lines); int off=rnd.Next(text.Length+1); int rem=0; string ins;
          int lm=rnd.Next(6);
          if(lm==0) ins="\n";
          else if(lm==1) ins="\n\n";
          else if(lm==2) ins="\n"+new[]{"日本語","# 見出し","- a","x","　","    c","```","---","|a|"," t","[a]: /x","<script>","</script>","<!--","-->","<div>","<a href=x>"}[rnd.Next(17)];
          else if(lm==3){ int p=text.IndexOf('\n',Math.Max(0,off-1)); if(p<0){ins="\n";} else {off=p; rem=1; ins="";} }
          else if(lm==4){ off=rnd.Next(text.Length); rem=Math.Min(text.Length-off,1+rnd.Next(30)); ins=""; }
          else { int p=text.IndexOf('\n',off); if(p<0) p=text.Length; off=p; ins="\n"; }
          var removed=text.Substring(off,rem); var nt=text.Substring(0,off)+ins+text.Substring(off+rem);
          lines=nt.Split('\n').ToList();
          if(PatchLines(ref model,lines,off,removed,ins)) patched++; else { fallback++; model=Full(lines); }
          var fl=Full(lines); int dd=Diff(model,fl);
          if(dd!=-1){ bad++; if(bad<=6){ Console.WriteLine("LINE MISMATCH round "+round+" at "+dd+" off="+off+" rem='"+removed.Replace("\n","\\n")+"' ins='"+ins.Replace("\n","\\n")+"'"); if(dd==-2){ int L=LineOf2(lines,off); for(int j=Math.Max(0,L-6);j<Math.Min(lines.Count,L+6);j++) Console.WriteLine("    "+j+" ["+fl.Lines[j].Kind+"] '"+lines[j]+"'"); } if(dd>=0){ Console.WriteLine("  patched: "+Sig(model.Lines[dd],model.Inlines[dd])+"\n  full:    "+Sig(fl.Lines[dd],fl.Inlines[dd])); for(int j=Math.Max(0,dd-8);j<Math.Min(lines.Count,dd+3);j++) Console.WriteLine("    "+j+" ["+fl.Lines[j].Kind+"/"+model.Lines[j].Kind+"] '"+lines[j]+"'"); } }
            model=fl; }
          continue;
        }
        int ln=rnd.Next(lines.Count); var s=lines[ln]; var old=s;
        int mode=rnd.Next(11);
        if(mode==0 && s.Length>0){ int p=rnd.Next(s.Length); s=s.Remove(p,1);} 
        else if(mode==1){ s=" "+s; }
        else if(mode==2 && s.Length>0 && s[0]==' '){ s=s.Substring(1); }
        else if(mode==5){ s=new string('#',1+rnd.Next(3))+" "+s; }
        else if(mode==6 && s.StartsWith("#")){ s=s.Substring(1); }
        else if(mode==7 && s.Length>0){ s="#"+s; }
        else if(mode==8){ for(int t=0;t<50;t++){ int c=rnd.Next(lines.Count); if(BlankT(lines[c])){ ln=c; s=lines[c]; old=s; break; } } s=s+new[]{"日本語","x","　","# 見出し","- a","*強*","1. n","> q","```","---","|a|"," t","    c","<script>","</script>","<!--","-->","<div>","<a href=x>y</a>"}[rnd.Next(19)]; }
        else if(mode==9){ s=""; }
        else if(mode==10){ s="　"; }
        else { int p=rnd.Next(s.Length+1); s=s.Insert(p, chars[rnd.Next(chars.Length)].ToString()); }
        lines[ln]=s;
        if(Patch(ref model,lines,ln,old)) patched++; else { fallback++; model=Full(lines); }
        var full=Full(lines); int d=Diff(model,full);
        if(d!=-1){ bad++; if(bad<=6){ Console.WriteLine("MISMATCH round "+round+" step "+step+" edit line "+ln+" at "+d+" old='"+old+"' new='"+s+"'"); if(d>=0){Console.WriteLine("  patched: "+Sig(model.Lines[d],model.Inlines[d])+"\n  full:    "+Sig(full.Lines[d],full.Inlines[d])); for(int j=Math.Max(0,ln-8);j<Math.Min(lines.Count,d+3);j++) Console.WriteLine("    "+j+" ["+full.Lines[j].Kind+"/"+model.Lines[j].Kind+"] '"+lines[j]+"'");} }
          model=full; }
      }
    }
    Console.WriteLine("shape patches="+shapeCount);
    Console.WriteLine("line patches="+linePatches);
    Console.WriteLine("patched="+patched+" fallback="+fallback+" bad="+bad);
    var failed=caseBad+lcase+bad;
    Console.WriteLine(failed==0?"OK":"NG（食い違い "+failed+" 件）");
    return failed==0?0:1;
  }
}
