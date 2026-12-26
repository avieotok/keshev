using System;using System.IO;using System.Text;using Keshev;
class T{static int Main(string[] a){
 Console.OutputEncoding=Encoding.UTF8; Paths.Ensure(); Engine.Unpack();
 var m=Model.Hebrew; if(!m.Ready) m.Download((p,t)=>{ if(p%25==0) Console.WriteLine(t); });
 Console.WriteLine("model size "+new FileInfo(m.FullPath).Length);
 var r=new Rec{Id="2026-12-26_18-40-05"}; File.Copy(a[0],r.Wav,true); r.Name="משה מהלוגיסטיקה";
 var t0=DateTime.Now; var x=Engine.Transcribe(r,m,p=>{}); Console.WriteLine("RESULT "+x+" len "+r.Length+" took "+(DateTime.Now-t0)); r.Text=x;
 long n=(long)(r.Length.TotalSeconds*32000)/2*2, c=Wav.Cut(r.Wav,0,n); var y=Engine.Transcribe(r,m,0,c,p=>{})+"\n"+Engine.Transcribe(r,m,c,n,p=>{}); Console.WriteLine("LIVE cut "+c/32000.0+"\n"+y); if(!y.Contains("ארגזים")) return 1;
 return x.Contains("ארגזים")||x.Contains("שלישי")?0:1;
}}
