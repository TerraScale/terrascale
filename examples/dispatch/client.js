const $=id=>document.getElementById(id)
const root='@@MOUNT@@'
const stops=['Praça do Sol','Rua Lisboa','Largo da Batata']
const kitchens=[[160,180],[640,180],[400,480]]
const homes=[[560,420],[320,120],[160,360]]
const states=['Queued','Preparing','Ready','On route','Delivered']
const colors=['#dafa51','#7de5ee','#ffb477','#ff94ca','#c5adff','#ffee88']
const guestOrders=new Set()
try{for(const id of JSON.parse(localStorage.getItem('dispatch.mine')||'[]'))guestOrders.add(id)}catch{}
let mine=guestOrders
const code=id=>'#'+id.slice(-5).toUpperCase()
const clock=new Intl.DateTimeFormat('en-GB',{timeZone:'America/Sao_Paulo',timeStyle:'medium'})
const escape=s=>String(s).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;')
let rows=[],places={},riders={},selected='',offset=0,tracks=[],busy=false,pending=false,region='',latency=0,pushes=0
const current=()=>rows.find(o=>o.id===selected)
const now=()=>Date.now()+offset
function fail(e){
 $('error').hidden=false
 $('error').textContent=e.message
}
async function request(path,body){
 const start=performance.now()
 const response=await fetch(root+'/'+path,{method:body===undefined?'GET':'POST',body,cache:'no-store'})
 const text=await response.text()
 if(!response.ok)throw Error(text.length<150&&text||'Dispatch is unavailable. Try again shortly.')
 if(path==='board'){
  latency=Math.round(performance.now()-start)
  region=response.headers.get('x-terrascale-region')||''
  $('region').textContent=[region.toUpperCase(),latency+' ms'].filter(Boolean).join(' · ')
 }
 return text
}
function marker([x,y],title,color,icon){
 const label=escape(title)
 return `<g transform="translate(${x} ${y})"><circle r="22" fill="#16221f" stroke="${color}" stroke-width="3"/><path d="${icon}" stroke="${color}" fill="none" stroke-linejoin="round" stroke-width="2.6"/><rect x="-72" y="25" width="144" height="29" rx="9" fill="#16221f"/><text fill="white" text-anchor="middle" y="46" font-size="17" font-weight="650">${label}</text></g>`
}
function draw(){
 $('pins').innerHTML=kitchens.map((point,i)=>marker(point,places['p'+i].name,'#ffb477','M-10 -3H10L7 -10H-7Z M-8 -3V9H8V-3 M-3 9V2H3V9')).join('')+homes.map((point,i)=>marker(point,stops[i],'#bba9ff','M-11 0L0 -10L11 0 M-8 -2V9H8V-2')).join('')
 let paths='',bikes=''
 const active=rows.filter(o=>o.stage<4&&o.id!==selected).slice(0,11).reverse()
 if(current())active.push(current())
 active.forEach((o,i)=>{
  const [x,y]=kitchens[Number(o.restaurant.slice(1))]
  const [a,b]=homes[o.destination]
  const mid=x===400?320:x===640?480:400
  const color=colors[Number(o.courier.slice(1))]
  const focus=o.id===selected
  const d=`M${x} ${y}H${mid}V${b}H${a}`
  paths+=`<path id="path${i}" d="${d}" fill="none" stroke="${color}" stroke-opacity="${focus?1:.62}" stroke-width="${focus?7:5}" stroke-linejoin="round" stroke-dasharray="${o.stage===3?'none':'10 8'}"/>`
  if(o.stage===4)return
  bikes+=`<g id="bike${i}" data-order="${o.id}" style="cursor:pointer"><title>${riders[o.courier].name} · ${code(o.id)}</title><circle r="19" fill="${color}" stroke="#18221e" stroke-width="3"/><path d="M-8 5H2L7 -6H2M-9 -3H-2L2 5" fill="none" stroke="#172520" stroke-width="2.5"/><g fill="none" stroke="#172520" stroke-width="2.2"><circle cx="-8" cy="5" r="4"/><circle cx="8" cy="5" r="4"/></g></g>`
 })
 $('routes').innerHTML=paths
 $('bikes').innerHTML=bikes
 tracks=active.map((o,i)=>({o,path:$('path'+i),bike:$('bike'+i)}))
 tick()
}
function tick(){
 $('clock').textContent=clock.format(Date.now())+' BRT'
 for(const {o,path,bike} of tracks){
  if(!bike)continue
  const elapsed=(now()-o.trace.at(-1).at)/1000
  const t=o.stage===3?Math.max(0,Math.min(1,elapsed/o.duration)):0
  const pt=path.getPointAtLength(45+t*(path.getTotalLength()-90))
  bike.setAttribute('transform',`translate(${pt.x} ${pt.y})`)
  if(o.id===selected&&$('eta'))$('eta').textContent=Math.max(0,Math.ceil(o.duration-elapsed))+' s left'
 }
}
function metrics(){
 const delays=rows.filter(o=>o.trace[1]?.source.startsWith('Queue')&&o.trace[1].at>=o.placed).map(o=>o.trace[1].at-o.placed).sort((a,b)=>a-b)
 const n=delays.length
 const median=(delays[Math.floor((n-1)/2)]+delays[Math.floor(n/2)])/2
 $('pickup').textContent=n?(median>=1000?(median/1000).toFixed(1)+' s':Math.round(median)+' ms'):'—'
 $('sample').textContent=n?'Median time from placing an order to its first queue worker update, across '+n+(n===1?' order.':' orders.'):'Waiting for the first queue worker update.'
 $('jobs').textContent=rows.reduce((count,o)=>count+o.trace.filter(step=>step.source.startsWith('Scheduled job')).length,0)
}
function trace(){
 $('runtime').textContent='Blood Wasm · '+$('region').textContent+' round trip · TerraScale live room “fleet”'
 const o=current()
 $('events').innerHTML=o?`<b>Order ${code(o.id)}</b><div>orders/${o.id}<br>↳ restaurants/${o.restaurant} · ${places[o.restaurant].name}<br>↳ couriers/${o.courier} · ${riders[o.courier].name}</div>`+o.trace.map((s,i)=>`<div><strong>${clock.format(s.at)} · ${states[i]} · +${((s.at-o.placed)/1000).toFixed(1)} s</strong>${escape(s.source)}</div>`).join('')+(o.proof?`<div>Files · ${escape(o.proof)}</div>`:''):'Place an order to inspect its events.'
}
let lastDetail='',placedUntil=0
function render(){
 const filter=$('filter').value
 const visible=rows.filter(o=>filter==='all'||filter==='active'&&o.stage<4||filter==='mine'&&mine.has(o.id)||filter==='done'&&o.stage===4)
 const waiting=performance.now()<placedUntil&&!current()
 if(!waiting){
  placedUntil=0
  if(!visible.some(o=>o.id===selected))selected=visible[0]?.id||''
 }
 $('kitchen').textContent=rows.filter(o=>o.stage<3).length
 $('road').textContent=rows.filter(o=>o.stage===3).length
 $('done').textContent=rows.filter(o=>o.stage===4).length
 const list=visible.map(o=>`<button class="ticket" aria-pressed="${selected===o.id}" data-order="${o.id}"><small class="code">${code(o.id)}</small><span>${places[o.restaurant].name}<em>${riders[o.courier].name} → ${stops[o.destination]}</em></span><b class="badge s${o.stage}">${states[o.stage]}</b></button>`).join('')||'<p class="empty">No matching orders. Start a new delivery.</p>'
 if($('list').innerHTML!==list)$('list').innerHTML=list
 const o=current()
 const detail=o?`<strong>${code(o.id)} · ${places[o.restaurant].dish} · R$ ${places[o.restaurant].price}</strong><p>${['Waiting for the queue consumer','Restaurant · '+places[o.restaurant].name,'Courier · '+riders[o.courier].name+' at pickup','Courier · '+riders[o.courier].name+' · <span id="eta"></span>','Delivered to '+stops[o.destination]+(o.proof?' · Photo saved':'')][o.stage]}</p><div class="action">${o.stage===3?'<label>Optional delivery photo <input id="photo" aria-label="Optional delivery photo" type="file" accept="image/jpeg,image/png,image/webp"></label>':''}${o.stage>0&&o.stage<4?`<button id="advance">${['','Mark ready','Pick up','Confirm delivery'][o.stage]}</button>`:''}${o.stage===4?'<button id="again">Order again</button>':''}<button id="history">View trace</button></div>`:waiting?'Loading your new order…':'Choose an order to follow its route.'
 if(detail!==lastDetail){$('detail').innerHTML=detail;lastDetail=detail}
 draw()
 trace()
}
async function refresh(){
 if(busy){pending=true;return}
 busy=true
 try{
  const data=JSON.parse(await request('board'))
  $('login').hidden=data.signedIn
  $('logout').hidden=!data.signedIn
  mine=data.signedIn?new Set(data.mine):guestOrders
  offset=data.now-Date.now()
  const index=page=>Object.fromEntries(page.items.map(r=>[r.id,r.data]))
  places=index(data.restaurants)
  riders=index(data.couriers)
  rows=data.orders.items.map(r=>({...r.data,id:r.id}))
  metrics()
  render()
  $('health').textContent='Online'
  $('health').className='online'
  $('new').disabled=false
 }catch(e){
  $('health').textContent='Retrying'
  $('health').className=''
  fail(e)
 }finally{
  busy=false
  if(pending){pending=false;refresh()}
 }
}
async function photo(file){
 if(!file)return ''
 if(file.size>8000000)throw Error('Choose a photo smaller than 8 MB.')
 const img=await createImageBitmap(file)
 const scale=Math.min(1,480/Math.max(img.width,img.height))
 const canvas=document.createElement('canvas')
 canvas.width=img.width*scale
 canvas.height=img.height*scale
 canvas.getContext('2d').drawImage(img,0,0,canvas.width,canvas.height)
 img.close()
 return canvas.toDataURL('image/jpeg',.65).split(',')[1]
}
$('new').disabled=true
$('new').onclick=()=>{
 $('menu').innerHTML=kitchens.map((_,i)=>{
  const p=places['p'+i]
  return `<label class="meal"><input type="radio" name="meal" value="${i}" ${i?'':'checked'}><span>${p.dish}<em>${p.name}</em></span>R$ ${p.price}</label>`
 }).join('')
 $('stop').innerHTML=stops.map((s,i)=>`<option value="${i}">${s}</option>`).join('')
 $('order').showModal()
}
$('checkout').onsubmit=async e=>{
 e.preventDefault()
 const button=e.submitter
 button.disabled=true
 $('error').hidden=true
 try{
  const id=await request('order',new FormData(e.target).get('meal')+','+$('stop').value)
  selected=id
  placedUntil=performance.now()+12000
  if(mine===guestOrders){
   mine.add(id)
   try{localStorage.setItem('dispatch.mine',JSON.stringify([...mine].slice(-80)))}catch{}
  }
  $('filter').value='all'
  render()
  $('list').scrollTop=0
  await refresh()
 }catch(e){fail(e)}finally{button.disabled=false;$('order').close()}
}
document.addEventListener('click',async e=>{
 const el=e.target.closest('[data-order],button')
 if(!el)return
 if(el.dataset.order){
  placedUntil=0
  selected=el.dataset.order
  if(el.closest('svg'))$('filter').value='all'
  render()
 }
 if(el.classList.contains('close'))el.closest('dialog').close()
 if(['inspect','history','measure'].includes(el.id)){$('measurement').open=el.id==='measure';$('document').open=false;$('network').open=false;$('trace').showModal()}
 if(el.id==='again'){
  const o=current()
  $('new').click()
  $('menu').querySelectorAll('input')[Number(o.restaurant.slice(1))].checked=true
  $('stop').value=String(o.destination)
 }
 if(el.id==='advance'){
  const o=current()
  el.disabled=true
  $('error').hidden=true
  try{
   await request('move',[o.id,o.stage,await photo($('photo')?.files[0])].join(','))
  }catch(e){fail(e)}finally{el.disabled=false;await refresh()}
 }
})
$('filter').onchange=()=>{placedUntil=0;render()}
new MutationObserver(()=>{
 $('pushes').textContent=++pushes
 refresh()
}).observe($('watch'),{subtree:true,childList:true,attributes:true,attributeFilter:['data-clock']})
async function start(){
 if(document.hidden)return
 try{await request('start','');await refresh()}catch(e){fail(e)}
}
setInterval(tick,matchMedia('(prefers-reduced-motion: reduce)').matches?1000:100)
setInterval(()=>{if(!document.hidden)refresh()},12000)
setInterval(start,50000)
document.addEventListener('visibilitychange',()=>{if(!document.hidden)refresh()})
await refresh()
await start()
$('document').ontoggle=async()=>{
 if(!$('document').open)return
 const o=current()
 if(!o){$('record').textContent='Select an order first.';return}
 $('record').textContent='Loading…'
 try{
  const row=JSON.parse(await request('document',o.id))
  $('record').textContent=JSON.stringify(row,null,2)
 }catch(e){$('record').textContent=e.message}
}
$('network').ontoggle=async()=>{
 if(!$('network').open)return
 $('lag').textContent='Loading region directory…'
 try{
  const regions=JSON.parse(await request('regions'))
  $('lag').textContent='Platform replication · 5 min median\n'+regions.map(r=>[r.region.toUpperCase(),r.status,r.replication?Math.round(r.replication.p50Ms)+' ms':''].filter(Boolean).join(' · ')).join('\n')
 }catch{$('lag').textContent='Region directory unavailable.'}
}
