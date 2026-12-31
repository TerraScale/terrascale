const speed=(()=>{
 const box=document.querySelector('.speed'),mount=box.dataset.mount
 const cities={gru:'São Paulo',fra:'Frankfurt',sjc:'San Jose'}
 const time=ms=>ms>=1000?(ms/1000).toFixed(1)+' s':ms<10?ms.toFixed(1)+' ms':Math.round(ms)+' ms'
 const calm=matchMedia('(prefers-reduced-motion: reduce)')
 let path=mount+'/_ts/v',busy=false,again,seen=0
 function set(name,value){
  const text=typeof value==='number'?time(value):value
  for(const e of document.querySelectorAll(`[data-speed="${name}"]`)){
   if(e.textContent===text)continue
   e.textContent=text
   if(!calm.matches)e.animate([{color:'var(--accent-text)'},{color:'var(--ink)'}],200)
  }
 }
 function region(code){
  if(!code)return
  const id=code.toUpperCase(),city=cities[code.toLowerCase()]??''
  set('server',id)
  box.querySelector('[data-speed=server]').dataset.city=city
  set('region',city?id+' '+city:id)
 }
 async function ask(){
  let r=await fetch(path+'?'+Math.random(),{method:path.endsWith('/v')?'GET':'HEAD',cache:'no-store',signal:AbortSignal.timeout(10000)})
  if(r.status===404&&path.endsWith('/v')){
   path='/atlas/hosts.json'
   r=await fetch(path+'?'+Math.random(),{method:'HEAD',cache:'no-store',signal:AbortSignal.timeout(10000)})
  }
  await r.arrayBuffer()
  if(!r.ok)throw Error()
  return r.headers.get('x-terrascale-region')
 }
 async function latency(){
  if(busy||document.hidden)return
  busy=true
  try{
   const times=[]
   region(await ask())
   for(let i=0;i<5;i++){
    const start=performance.now()
    const code=await ask()
    times.push(performance.now()-start)
    region(code)
   }
   set('latency',times.sort((a,b)=>a-b)[2])
  }catch{set('latency','offline')}finally{busy=false}
 }
 function acted(){
  clearTimeout(again)
  again=setTimeout(latency,600)
 }
 function timing(list){
  for(const entry of list){
   const values=Object.fromEntries((entry.serverTiming??[]).map(x=>[x.name,x.duration]))
   if(!('db' in values)||entry.responseStart<seen)continue
   seen=entry.responseStart
   set('db',values.db)
   if('app' in values)set('app',values.app)
  }
 }
 new PerformanceObserver(l=>timing(l.getEntries())).observe({type:'navigation',buffered:true})
 new PerformanceObserver(l=>timing(l.getEntries())).observe({type:'resource',buffered:true})
 function loaded(){
  setTimeout(()=>{
   const n=performance.getEntriesByType('navigation')[0]
   if(n?.loadEventEnd)set('load',n.loadEventEnd-n.startTime)
   latency()
  })
 }
 if(document.readyState==='complete')loaded()
 else addEventListener('load',loaded)
 setInterval(latency,15000)
 document.addEventListener('visibilitychange',()=>document.hidden||latency())
 return{set,acted}
})()
