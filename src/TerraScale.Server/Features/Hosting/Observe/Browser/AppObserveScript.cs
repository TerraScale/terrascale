using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Hosting.Observe.Browser;

internal static class AppObserveScript
{
    public const string ScriptPath = "/_ts/o.js";
    public const string IngestPath = "/_ts/o";
    public const string ContentType = "application/javascript; charset=utf-8";

    public const string Source =
        "(()=>{\"use strict\";"
        + "var n=navigator,w=window,d=document,l=location,h=history,p=performance;"
        + "if(n.doNotTrack===\"1\"||w.doNotTrack===\"1\"||n.msDoNotTrack===\"1\"||n.globalPrivacyControl===true)return;"
        + "var cfg=d.currentScript&&d.currentScript.dataset||{},wantA=cfg.a!==\"0\",wantB=cfg.b!==\"0\";"
        + "var ep=\"/_ts/o\",cp=l.pathname,vs=d.hidden?0:p.now(),vt=0,ec=0,lcp=0,inp=0,cls=0,cs=0,cf=0,cl=0,vsd=0;"
        + "function send(list){"
        + "if(!list.length)return;"
        + "var body=JSON.stringify(list.length===1?list[0]:{e:list});"
        + "if(n.sendBeacon){try{if(n.sendBeacon(ep,new Blob([body],{type:\"application/json\"})))return}catch(_){}}"
        + "if(w.fetch){try{w.fetch(ep,{method:\"POST\",body:body,headers:{\"content-type\":\"application/json\"},keepalive:true,credentials:\"omit\"}).catch(function(){})}catch(_){}}"
        + "}"
        + "function utm(s){if(!s||s.indexOf(\"utm_\")<0)return undefined;return s.slice(0,512)}"
        + "function pv(ref){if(!wantA)return;var o={t:\"pv\",p:cp};if(ref)o.r=ref.slice(0,256);var q=utm(l.search);if(q)o.q=q;send([o])}"
        + "function acc(){if(vs>0){vt+=p.now()-vs;vs=0}}"
        + "function flush(withV){"
        + "var out=[];"
        + "if(wantA){acc();var ms=Math.min(1800000,Math.round(vt));vt=0;if(ms>0)out.push({t:\"lv\",p:cp,d:ms});"
        + "if(withV&&!vsd&&(lcp>0||inp>0||cls>0)){vsd=1;var v={t:\"vt\",p:cp};if(lcp>0)v.lcp=Math.round(lcp);if(inp>0)v.inp=Math.round(inp);if(cls>0)v.cls=Math.round(cls*10000)/10000;out.push(v)}}"
        + "send(out)}"
        + "function nav(){var np=l.pathname;if(np===cp)return;flush(false);cp=np;vs=d.hidden?0:p.now();pv(\"\")}"
        + "function wrap(m){var orig=h[m];if(typeof orig!==\"function\")return;h[m]=function(){var r=orig.apply(this,arguments);nav();return r}}"
        + "if(wantA){"
        + "pv(d.referrer||\"\");"
        + "wrap(\"pushState\");wrap(\"replaceState\");"
        + "w.addEventListener(\"popstate\",nav);"
        + "d.addEventListener(\"datastar-navigate\",nav);"
        + "d.addEventListener(\"visibilitychange\",function(){if(d.hidden){flush(true)}else if(!vs){vs=p.now()}});"
        + "w.addEventListener(\"pagehide\",function(){flush(true)});"
        + "if(w.PerformanceObserver){"
        + "try{new PerformanceObserver(function(list){var es=list.getEntries();if(es.length)lcp=es[es.length-1].startTime}).observe({type:\"largest-contentful-paint\",buffered:true})}catch(_){}"
        + "try{new PerformanceObserver(function(list){var es=list.getEntries();for(var i=0;i<es.length;i++){var e=es[i];if(e.hadRecentInput)continue;if(cs&&e.startTime-cl<1000&&e.startTime-cf<5000){cs+=e.value;cl=e.startTime}else{cs=e.value;cf=e.startTime;cl=e.startTime}if(cs>cls)cls=cs}}).observe({type:\"layout-shift\",buffered:true})}catch(_){}"
        + "try{var ix={};new PerformanceObserver(function(list){var es=list.getEntries();for(var i=0;i<es.length;i++){var e=es[i],id=e.interactionId;if(!id)continue;var cur=ix[id]||0;if(e.duration>cur){ix[id]=e.duration;if(e.duration>inp)inp=e.duration}}}).observe({type:\"event\",buffered:true,durationThreshold:16})}catch(_){}"
        + "}"
        + "w.tsTrack=function(name,props){"
        + "if(typeof name!==\"string\"||!name)return;"
        + "var ev={t:\"ev\",n:name.slice(0,64)};"
        + "if(props&&typeof props===\"object\"){var pr={},c=0,ks=Object.keys(props);for(var i=0;i<ks.length&&c<10;i++){var k=ks[i],v=props[k];if(v===null||v===undefined)continue;if(typeof v===\"string\"||typeof v===\"number\"||typeof v===\"boolean\"){pr[k.slice(0,32)]=typeof v===\"string\"?v.slice(0,128):v;c++}}if(c>0)ev.pr=pr}"
        + "send([ev])}}"
        + "if(wantB){"
        + "function err(msg,type,stack,file,line,col,unh){"
        + "if(ec>=10)return;ec++;"
        + "var o={t:\"er\",m:String(msg||\"Error\").slice(0,1024),p:cp};"
        + "if(type)o.y=String(type).slice(0,64);"
        + "if(stack)o.s=String(stack).slice(0,2048);"
        + "if(file)o.f=String(file).slice(0,256);"
        + "if(line>0)o.l=line|0;"
        + "if(col>0)o.c=col|0;"
        + "if(unh)o.u=true;"
        + "send([o])}"
        + "w.addEventListener(\"error\",function(e){if(!e.error&&!e.message)return;var x=e.error;err(x&&x.message||e.message,x&&x.name||\"Error\",x&&x.stack,e.filename,e.lineno,e.colno,false)});"
        + "w.addEventListener(\"unhandledrejection\",function(e){var r=e.reason;if(r&&typeof r===\"object\"){err(r.message||\"Unhandled rejection\",r.name||\"UnhandledRejection\",r.stack,\"\",0,0,true)}else{err(String(r||\"Unhandled rejection\"),\"UnhandledRejection\",\"\",\"\",0,0,true)}})"
        + "}})();";

    public static readonly byte[] Bytes = Encoding.UTF8.GetBytes(Source);

    public static readonly string ETag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Bytes).AsSpan(0, 8))}\"";
}
