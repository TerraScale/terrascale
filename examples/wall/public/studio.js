(()=>{
const rows=[
 ['HTTP routes','Open the print studio'],
 ['Cookies and forms','Recognise this browser for 15 minutes'],
 ['HTML and assets','Load the studio controls'],
 ['Read','Read back the three views'],
 ['Filter and cursor','Page through one set of tiles'],
 ['Write','Publish the selected tiles'],
 ['Optimistic concurrency','Rename only an unchanged tile'],
 ['Bulk','Index the sky, lake and trees'],
 ['Transactions','Update both reflection titles together'],
 ['Analytics and search','Count, match titles and compare colours'],
 ['Tenancy','Check the session’s wall scope'],
 ['Auth','Check sign-in and tile highlights'],
 ['Account links','Return here after sign-in or sign-out'],
 ['Files','Inspect and download SVG and XML'],
 ['Uploads','Read a private text stencil'],
 ['Queue','Lease and review print proofs'],
 ['Queue consumer','Turn a print request into a job'],
 ['Jobs','Render a tile and schedule deletion'],
 ['Cron','Expire prints and compact old strokes'],
 ['Secrets and fetch','Read the USGS feed with the studio agent'],
 ['AI streaming','Turn one public edit into a colour without AI'],
 ['Crypto','Check the signature and sign the XML receipt'],
 ['Live and Datastar','Watch the gallery count'],
 ['Rooms and sockets','Count connected brushes'],
 ['Page cache','Refresh the latest title after publishing'],
 ['App calls and discovery','Ask Radar about its strongest quake'],
 ['Menu, permissions and tools','Describe the stamp tool'],
 ['Payments','Optional tip'],
 ['Log and telemetry','Capture a missing proof'],
 ['Instances','Count calls on the room instance'],
 ['Custom trace spans','Time a broken link lookup']
]
const fields=new Map()
for(const [name,label] of rows){
 const row=document.createElement('div'),title=document.createElement('strong'),info=document.createElement('small'),value=document.createElement('output')
 title.textContent=name
 info.textContent=label
 value.textContent='–'
 row.append(title,info,value)
 $('proofRows').append(row)
 fields.set(name,value)
}
function record(key,value){
 const target=fields.get(key)
 if(!target)return
 target.textContent=value
 target.parentElement.dataset.ready='true'
}
record('Payments','off, no payment account connected')
record('HTML and assets',document.currentScript.src.split('/').at(-1)+' loaded')
function roomStatus(){
 if(currentInstance)record('Instances',currentInstance.key+' · '+currentInstance.calls+(currentInstance.calls===1?' call':' calls')+' at join')
 if(me)record('Rooms and sockets',visitors.size+' here now')
}
setInterval(roomStatus,1000)
let ticket='',pixels='',feed,opening,busyTour=false
const note=value=>$('studioNote').textContent=value
const colourMap=new Map(colors.map((h,i)=>[parseInt(h.slice(1),16),i.toString(16)]))
function sample(x,y){
 const rgb=ctx.getImageData(Math.min(112,Math.max(0,x-8)),Math.min(70,Math.max(0,y-5)),16,10).data
 let tile=''
 for(let i=0;i<rgb.length;i+=4)tile+=colourMap.get((rgb[i]<<16)+(rgb[i+1]<<8)+rgb[i+2])??'0'
 return tile
}
function pick(){
 pixels=sample(pos%128,pos>>7)
 $('picked').textContent='Tile near '+pos%128+', '+(pos>>7)
}
function tiles(items){
 $('tiles').replaceChildren()
 for(const item of items){
  const button=document.createElement('button'),preview=document.createElement('canvas')
  preview.width=16
  preview.height=10
  const pen=preview.getContext('2d')
  Array.from(item.Pixels).forEach((p,i)=>{pen.fillStyle=colors[parseInt(p,16)];pen.fillRect(i%16,i>>4,1,1)})
  button.append(preview,document.createTextNode(item.Title))
  button.onclick=()=>{pixels=item.Pixels;$('picked').textContent=item.Title}
  $('tiles').append(button)
 }
}
function link(name,url){
 const a=document.createElement('a')
 a.href=url
 a.textContent=name
 $('downloads').append(a)
}
async function post(path,body){
 const response=await fetch(root+path,{method:'POST',headers:{'X-Wall':'studio'},body})
 if(!response.ok)throw Error(response.status===429?'Studio limit reached. Try again in a minute.':'Request failed ('+response.status+').')
 return response
}
async function run(action){
 if(!pixels)pick()
 const body=new URLSearchParams({action,pixels,query:$('query').value,ticket})
 if(action==='index'){
  for(const [i,[x,y]] of [[63,15],[72,54],[35,46]].entries())body.set('tile'+i,sample(x,y))
 }
 const result=await (await post('/studio',body)).json()
 for(const [k,v] of Object.entries(result.Results))record(k,v)
 if(result.Account){
  const signed=result.Account.includes('logout')
  $('account').href=result.Account
  $('account').textContent=signed?'Sign out':'Sign in to save a tile'
  $('private').hidden=$('save').hidden=!signed
  $('tiles').style.outline=result.Accent?'2px solid var(--blue)':''
 }
 if(result.Items)tiles(result.Items)
 if(result.Ticket){
  ticket=result.Ticket
  $('downloads').replaceChildren()
  document.querySelector('[data-action=check]').disabled=false
 }
 if(result.Download){
  $('downloads').replaceChildren()
  link('Download SVG',result.Download)
  link('Signed receipt',result.Receipt)
  document.querySelector('[data-action=delete]').disabled=false
 }
 if(action==='delete'){
  ticket=''
  $('downloads').replaceChildren()
  document.querySelector('[data-action=delete]').disabled=document.querySelector('[data-action=check]').disabled=true
 }
 if(action==='fetch')await colourStream()
 if(action==='index')await latest()
 note(Object.values(result.Results).join(' · '))
 return result
}
async function latest(){
 const res=await fetch(root+'/edition')
 if(res.ok)$('gallery').textContent=await res.text()
}
function watch(){
 if(feed)return
 feed=new EventSource(root+'/feed')
 feed.onopen=()=>record('Live and Datastar','Gallery stream connected')
 feed.addEventListener('datastar-patch-signals',event=>{
  const signals=JSON.parse(event.data.replace(/^signals /,''))
  $('gallery').textContent=signals.tiles+' recent tiles'
  record('Live and Datastar',$('gallery').textContent)
 })
 feed.onerror=()=>{feed?.close();feed=null;record('Live and Datastar','Gallery stream closed')}
}
async function colourStream(){
 try{
  const res=await fetch(root+'/stream',{signal:AbortSignal.timeout(12000)})
  if(!res.ok)return record('AI streaming','Public stream HTTP '+res.status)
  const match=(await res.text()).match(/data: *(\d+)/)
  if(!match)return record('AI streaming','No colour received')
  select(Number(match[1]))
  record('AI streaming',names[selected]+' from Wikimedia')
 }catch{record('AI streaming','Public stream unavailable')}
}
async function open(){
 if(!opening)opening=run('open').then(()=>{watch();return latest()}).catch(error=>{opening=null;throw error})
 return opening
}
for(const id of ['studio','hood'])$(id).ontoggle=()=>{
 if($(id).open)open().catch(e=>note(e.message))
 else if(!$('studio').open&&!$('hood').open){feed?.close();feed=opening=null}
}
$('sample').onclick=pick
for(const button of document.querySelectorAll('[data-action]'))button.onclick=async()=>{
 try{
  await open()
  const action=button.dataset.action
  await run(action)
  if(action==='export')note('Queued. Check your print in a few seconds.')
 }catch(e){note(e.message)}
}
$('save').onclick=async()=>{
 try{note(await (await post('/save',new URLSearchParams({pixels}))).text())}catch(e){note(e.message)}
}
$('stencil').onchange=async()=>{
 const file=$('stencil').files[0]
 if(!file)return
 if(file.size>262144)return note('Choose a file up to 256 KB.')
 const body=new FormData()
 body.append('stencil',file)
 try{
  const pattern=await (await post('/stencil',body)).text()
  if(!/^[01]{160}$/.test(pattern))throw Error('Invalid stencil')
  tiles([{Title:'Private stencil',Pixels:pattern.replaceAll('1',selected.toString(16))}])
  record('Uploads',file.size+' bytes · original deleted')
  note('Choose your private stencil to preview it.')
 }catch(e){note(e.message)}
}
$('tour').onclick=async()=>{
 if(busyTour)return
 busyTour=true
 $('tour').disabled=true
 const wait=ms=>new Promise(resolve=>setTimeout(resolve,ms))
 try{
  await open()
  roomStatus()
  for(const action of ['index','search','tools','break','fetch','export']){
   $('progress').textContent=action+'…'
   await run(action)
  }
  for(let i=0;i<8;i++){
   await wait(1700)
   if((await run('check')).Download)break
  }
  await run('proof')
  await run('open')
  $('progress').textContent=[...fields.values()].filter(o=>o.textContent!=='–').length+' of '+rows.length+' results · see Print studio for downloads'
 }catch(e){$('progress').textContent=e.message}
 finally{busyTour=false;$('tour').disabled=false}
}
})()
