const $=q=>document.querySelector(q)
const list=$('#list'),box=$('#text'),people=new Map(),shown=new Map(),waiting=new Map()
const calm=matchMedia('(prefers-reduced-motion: reduce)').matches
const day=86400000
let me='',socket,tries=0,oldest=0,more=false,loading=false,unread=0,typed=0,ready=false
const animals=['Otter','Lynx','Heron','Fox','Gecko','Puffin','Badger','Koala','Marten','Toucan']
const store={get:k=>{try{return localStorage.getItem('chat-'+k)}catch{return null}},set:(k,v)=>{try{localStorage.setItem('chat-'+k,v)}catch{}}}
let name=store.get('name')||animals[Math.random()*animals.length|0]+' '+(10+Math.random()*90|0)
store.set('name',name)
const field=$('#name')
field.value=name
const el=(tag,cls,text)=>{const e=document.createElement(tag);if(cls)e.className=cls;if(text!=null)e.textContent=text;return e}
const icon=id=>{const s=document.createElementNS('http://www.w3.org/2000/svg','svg');s.setAttribute('aria-hidden','true');const u=document.createElementNS('http://www.w3.org/2000/svg','use');u.setAttribute('href','#i-'+id);s.append(u);return s}
const clock=ms=>{const s=Math.round(ms/1000);return(s/60|0)+':'+String(s%60).padStart(2,'0')}
const hue=id=>['#2158e8','#047857','#0369a1','#b45309','#0f766e','#475569','#9f1239','#1d4ed8'][parseInt(id.slice(0,6)||'0',16)%8]
const face=(id,who)=>{const f=el('i','face',(who||'?').trim().slice(0,1).toUpperCase());f.style.background=hue(id);return f}
const send=note=>socket?.readyState===1&&(socket.send(JSON.stringify(note)),true)
const near=()=>list.scrollHeight-list.scrollTop-list.clientHeight<140
const bottom=smooth=>list.scrollTo({top:list.scrollHeight,behavior:smooth&&!calm?'smooth':'auto'})

function notice(text,bad){
 const n=$('#notice')
 n.textContent=text
 n.classList.toggle('bad',!!bad)
 clearTimeout(notice.timer)
 if(text)notice.timer=setTimeout(()=>n.textContent='',5000)
}
function words(text){
 const p=el('p')
 let last=0
 for(const m of text.matchAll(/https?:\/\/[^\s<>"]+/g)){
  p.append(text.slice(last,m.index))
  const a=el('a','',m[0])
  a.href=m[0];a.target='_blank';a.rel='noopener noreferrer nofollow'
  p.append(a)
  last=m.index+m[0].length
 }
 p.append(text.slice(last))
 return p
}
const source=m=>m.local||'/chat/media?f='+encodeURIComponent(m.file)
function picture(m){
 const b=el('button','picture')
 b.type='button'
 b.setAttribute('aria-label','Open picture')
 const i=new Image(m.w||undefined,m.h||undefined)
 i.alt='Picture from '+m.name
 i.loading='lazy'
 i.decoding='async'
 i.src=source(m)
 i.onerror=()=>b.classList.add('lost')
 b.style.aspectRatio=(m.w||4)+'/'+(m.h||3)
 b.append(i)
 b.onclick=()=>{$('#large').src=i.src;$('#viewer').showModal()}
 return b
}
function draw(m){
 const mine=m.from===me,row=el('li',mine?'mine':'')
 row.dataset.at=m.at
 row.dataset.from=m.from
 row.append(face(m.from,m.name))
 const body=el('div','body'),head=el('header')
 head.append(el('b','',mine?'You':m.name),el('time','',new Date(m.at).toLocaleTimeString([],{hour:'2-digit',minute:'2-digit'})))
 const bubble=el('div','bubble')
 if(m.kind==='image')bubble.append(picture(m))
 if(m.kind==='voice')bubble.append(player(m))
 if(m.text)bubble.append(words(m.text))
 const act=el('button','act')
 act.type='button'
 act.append(icon(mine?'trash':'flag'))
 act.title=mine?'Delete for everyone':'Report. Three reports remove a message.'
 act.setAttribute('aria-label',act.title)
 act.onclick=()=>{
  if(!act.classList.contains('sure')){act.classList.add('sure');act.append(el('span','',mine?'Delete?':'Report?'));setTimeout(()=>{act.classList.remove('sure');act.querySelector('span')?.remove()},3000);return}
  send({t:mine?'delete':'flag',id:row.dataset.id})
 }
 const line=el('div','line')
 line.append(bubble,act)
 body.append(head,line)
 row.append(body)
 return row
}
function group(row){
 for(const r of [row,row.nextElementSibling]){
  if(!r?.dataset?.from)continue
  const p=r.previousElementSibling
  r.classList.toggle('same',p?.dataset?.from===r.dataset.from&&r.dataset.at-p.dataset.at<240000)
 }
}
function place(m,{top,fresh}={}){
 if(shown.has(m.id))return
 const row=draw(m)
 row.dataset.id=m.id
 shown.set(m.id,row)
 if(top)$('#start').after(row)
 else list.append(row)
 group(row)
 if(fresh&&!calm)row.animate([{opacity:0,transform:'translateY(10px)'},{opacity:1,transform:'none'}],{duration:220,easing:'cubic-bezier(.2,.7,.2,1)'})
 return row
}
function remove(id){
 const row=shown.get(id)
 if(!row)return
 shown.delete(id)
 const next=row.nextElementSibling
 const end=()=>{row.remove();if(next)group(next);empty()}
 calm?end():row.animate([{opacity:1},{opacity:0,transform:'scale(.96)'}],180).onfinish=end
}
const empty=()=>$('#empty').hidden=shown.size+waiting.size>0||!ready
async function load(){
 if(loading)return
 loading=true
 const r=await fetch('/chat/history'+(oldest?'?before='+oldest:''),{cache:'no-store'}).catch(()=>0)
 loading=false
 if(!r?.ok)return notice('Could not load messages. Trying again.',true)
 const h=await r.json()
 me=h.me
 more=h.more
 const height=list.scrollHeight,first=!oldest,stick=near()
 for(const m of h.items)place(m,{top:true})
 if(h.items.length)oldest=h.items.at(-1).at
 ready=true
 empty()
 $('#start').textContent=more?'':'Messages, pictures and voice disappear after 24 hours'
 first||stick?bottom():list.scrollTop+=list.scrollHeight-height
}
async function catchUp(){
 const r=await fetch('/chat/history',{cache:'no-store'}).catch(()=>0)
 if(!r?.ok)return
 const h=await r.json(),stick=near()
 for(const m of h.items.reverse())if(!shown.has(m.id)&&m.at>=(+list.lastElementChild?.dataset.at||0))place(m)
 if(stick)bottom()
}
list.addEventListener('scroll',()=>{
 if(list.scrollTop<200&&more)load()
 if(near()){unread=0;pill()}
},{passive:true})
function pill(){
 const p=$('#pill')
 p.hidden=!unread
 p.textContent=unread===1?'1 new message':unread+' new messages'
 document.title=(document.hidden&&unread?'('+unread+') ':'')+'Chat · TerraScale demo'
}
$('#pill').onclick=()=>{unread=0;pill();bottom(true)}
document.addEventListener('visibilitychange',()=>{if(!document.hidden&&near()){unread=0}pill();if(!document.hidden&&socket?.readyState>1)connect()})

function say(note,local){
 const cid=Math.random().toString(36).slice(2),stick=true
 const row=draw({from:me,name,text:'',kind:'text',at:Date.now(),...note,local})
 row.classList.add('sending')
 list.append(row)
 group(row)
 waiting.set(cid,{row,start:performance.now(),note})
 empty()
 if(stick)bottom(true)
 return{cid,row,go(extra){
  const w=waiting.get(cid)
  if(!w)return
  w.start=performance.now()
  if(!send({t:'say',cid,...note,...extra}))fail(cid,'You are offline. Tap to send again.',()=>this.go(extra))
  else w.timer=setTimeout(()=>fail(cid,'Not delivered. Tap to send again.',()=>this.go(extra)),10000)
 }}
}
function fail(cid,why,again){
 const w=waiting.get(cid)
 if(!w)return
 clearTimeout(w.timer)
 w.row.classList.remove('sending')
 w.row.querySelector('.retry')?.remove()
 const b=el('button','retry',why)
 b.type='button'
 b.onclick=()=>{b.remove();if(again){w.row.classList.add('sending');again()}else{waiting.delete(cid);w.row.remove();empty()}}
 w.row.querySelector('.body').append(b)
}
function said(e){
 const w=waiting.get(e.cid),stick=near()
 speed.set('db',e.db)
 if(w&&e.line.from===me){
  clearTimeout(w.timer)
  waiting.delete(e.cid)
  speed.set('own',performance.now()-w.start)
  w.row.classList.remove('sending')
  w.row.querySelector('.retry')?.remove()
  if(shown.has(e.line.id)){w.row.remove();return}
  w.row.dataset.id=e.line.id
  w.row.dataset.at=e.line.at
  shown.set(e.line.id,w.row)
  return
 }
 place(e.line,{fresh:true})
 empty()
 people.get(e.line.from)&&(people.get(e.line.from).typing=0,typing())
 if(stick&&!document.hidden)bottom(true)
 else{unread++;pill()}
}

function connect(){
 clearTimeout(connect.timer)
 if(socket?.readyState<2)return
 const s=socket=new WebSocket((location.protocol==='http:'?'ws://':'wss://')+location.host+'/chat/live')
 s.binaryType='arraybuffer'
 s.onopen=()=>{
  const again=tries>0||ready
  tries=0
  state('on')
  send({t:'hello',name})
  if(voice.on)send({t:'voice',on:true})
  if(again)catchUp()
 }
 s.onmessage=e=>{
  if(typeof e.data!=='string')return voice.hear(e.data)
  const m=JSON.parse(e.data)
  if(m.t==='say')said(m)
  else if(m.t==='here'){
   const old=people.get(m.id)
   people.set(m.id,{...old,name:m.name,voice:m.voice,seen:Date.now()})
   if(m.ask&&m.id!==me)setTimeout(()=>send({t:'here'}),Math.random()*400)
   crowd()
  }
  else if(m.t==='left'){if(m.id!==me){people.delete(m.id);crowd()}}
  else if(m.t==='typing'){const p=people.get(m.id);if(p){p.typing=Date.now();typing()}}
  else if(m.t==='gone')remove(m.id)
  else if(m.t==='flagged')notice('Thank you. The message was reported.')
  else if(m.t==='no'){m.cid&&waiting.has(m.cid)?fail(m.cid,m.why+' Tap to remove.'):notice(m.why,true)}
 }
 s.onclose=()=>{
  if(socket!==s)return
  state('off')
  connect.timer=setTimeout(connect,Math.min(8000,400*2**tries++)+Math.random()*300)
 }
}
function state(s){
 document.body.dataset.net=s
 $('#net').textContent=s==='on'?'Live':'Reconnecting…'
}
setInterval(()=>{
 if(!document.hidden||voice.on)send({t:'here'})
 for(const[id,p]of people)if(id!==me&&Date.now()-p.seen>70000)people.delete(id)
 crowd()
 for(const[id,row]of shown)if(Date.now()-row.dataset.at>day)remove(id)
},20000)
function crowd(){
 const ul=$('#people'),all=[...people].sort((a,b)=>(b[0]===me)-(a[0]===me)||a[1].name.localeCompare(b[1].name))
 for(const e of document.querySelectorAll('.count'))e.textContent=all.length||1
 const inCall=all.filter(p=>p[1].voice)
 $('#calling').textContent=inCall.length?inCall.length===1?'1 person is talking':inCall.length+' people are talking':'Nobody is talking yet'
 ul.replaceChildren(...all.map(([id,p])=>{
  const li=el('li')
  li.dataset.id=id
  li.append(face(id,p.name),el('span','',id===me?p.name+' (you)':p.name))
  if(p.voice){li.classList.add('voice');li.append(icon('mic'))}
  return li
 }))
 $('#stage').replaceChildren(...inCall.map(([id,p])=>{
  const s=el('span')
  s.dataset.id=id
  s.title=p.name
  s.append(face(id,p.name),el('em','',id===me?'You':p.name))
  return s
 }))
}
function typing(){
 const now=Date.now(),who=[...people].filter(([id,p])=>id!==me&&now-(p.typing||0)<3500).map(([,p])=>p.name)
 $('#typing').textContent=!who.length?'':who.length===1?who[0]+' is typing':who.length===2?who.join(' and ')+' are typing':who.length+' people are typing'
 clearTimeout(typing.timer)
 if(who.length)typing.timer=setTimeout(typing,1000)
}
field.onchange=()=>{
 const n=field.value.trim().slice(0,24)
 if(!n)return void(field.value=name)
 name=n
 store.set('name',n)
 send({t:'name',name:n})
 notice('You are now '+n)
}
field.onkeydown=e=>{if(e.key==='Enter')field.blur()}

const grow=()=>{box.style.height='auto';box.style.height=Math.min(box.scrollHeight,160)+'px';$('#bar').classList.toggle('full',!!box.value.trim())}
box.oninput=()=>{
 grow()
 if(box.value&&Date.now()-typed>2000){typed=Date.now();send({t:'typing'})}
}
$('#bar').onsubmit=e=>{
 e.preventDefault()
 const text=box.value.trim()
 if(!text)return
 box.value=''
 grow()
 typed=0
 say({text}).go()
 speed.acted()
 box.focus()
}
box.onkeydown=e=>{if(e.key==='Enter'&&!e.shiftKey&&!e.isComposing&&!matchMedia('(pointer:coarse)').matches){e.preventDefault();$('#bar').requestSubmit()}}

async function put(blob,file){
 const f=new FormData()
 f.append('file',blob,file)
 const r=await fetch('/chat/upload',{method:'POST',body:f})
 if(!r.ok)throw Error(r.status===413?'That file is too large.':r.status===429?'Too many files. Try again in a minute.':'The file could not be sent.')
 return(await r.json()).file
}
async function shrink(file){
 const b=await createImageBitmap(file,{imageOrientation:'from-image'})
 const k=Math.min(1,1600/Math.max(b.width,b.height)),c=document.createElement('canvas')
 c.width=Math.max(1,Math.round(b.width*k));c.height=Math.max(1,Math.round(b.height*k))
 const x=c.getContext('2d')
 x.fillStyle='#fff'
 x.fillRect(0,0,c.width,c.height)
 x.drawImage(b,0,0,c.width,c.height)
 b.close()
 for(const q of[.84,.7,.5]){
  const blob=await new Promise(r=>c.toBlob(r,'image/jpeg',q))
  if(blob.size<1900000)return{blob,w:c.width,h:c.height}
 }
 throw Error('That picture is too large.')
}
async function pictures(files){
 for(const file of[...files].filter(f=>f.type.startsWith('image/')).slice(0,6)){
  let item
  try{
   const{blob,w,h}=await shrink(file)
   const note={kind:'image',w,h}
   item=say(note,URL.createObjectURL(blob))
   item.go({file:await put(blob,'picture.jpg')})
  }catch(e){
   const why=e.message&&!/decode|bitmap/i.test(e.message)?e.message:'This picture cannot be read.'
   item?fail(item.cid,why+' Tap to remove.'):notice(why,true)
  }
 }
}
$('#file').onchange=e=>{pictures(e.target.files);e.target.value=''}
$('#attach').onclick=()=>$('#file').click()
box.onpaste=e=>{if(e.clipboardData.files.length){e.preventDefault();pictures(e.clipboardData.files)}}
let drags=0
addEventListener('dragenter',e=>{if(e.dataTransfer.types.includes('Files')){drags++;document.body.classList.add('drop')}})
addEventListener('dragleave',()=>{if(--drags<=0){drags=0;document.body.classList.remove('drop')}})
addEventListener('dragover',e=>e.preventDefault())
addEventListener('drop',e=>{e.preventDefault();drags=0;document.body.classList.remove('drop');pictures(e.dataTransfer.files)})
$('#viewer').onclick=()=>$('#viewer').close()

const steps=[7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767]
const moves=[-1,-1,-1,-1,2,4,6,8]
const size=640,packet=4+size/2
const coder={at:0,index:0}
function pack(pcm){
 const out=new Uint8Array(packet)
 new DataView(out.buffer).setInt16(0,coder.at,true)
 out[2]=coder.index
 let peak=0
 for(let i=0;i<size;i++){
  const v=Math.max(-32768,Math.min(32767,pcm[i]*32767|0))
  peak=Math.max(peak,Math.abs(v))
  let step=steps[coder.index],d=v-coder.at,code=0
  if(d<0){code=8;d=-d}
  let back=step>>3
  if(d>=step){code|=4;d-=step;back+=step}
  if(d>=step>>1){code|=2;d-=step>>1;back+=step>>1}
  if(d>=step>>2){code|=1;back+=step>>2}
  coder.at=Math.max(-32768,Math.min(32767,coder.at+(code&8?-back:back)))
  coder.index=Math.max(0,Math.min(88,coder.index+moves[code&7]))
  out[4+(i>>1)]|=i&1?code<<4:code
 }
 out[3]=Math.min(255,Math.sqrt(peak/32767)*255|0)
 return out
}
function unpack(bytes,to,offset){
 let at=new DataView(bytes.buffer,bytes.byteOffset).getInt16(0,true),index=Math.min(88,bytes[2])
 for(let i=0;i<size;i++){
  const code=i&1?bytes[4+(i>>1)]>>4:bytes[4+(i>>1)]&15,step=steps[index]
  let d=step>>3
  if(code&4)d+=step
  if(code&2)d+=step>>1
  if(code&1)d+=step>>2
  at=Math.max(-32768,Math.min(32767,at+(code&8?-d:d)))
  index=Math.max(0,Math.min(88,index+moves[code&7]))
  to[offset+i]=at/32768
 }
}
const worklet=`
registerProcessor('take',class extends AudioWorkletProcessor{
 constructor(){super();this.out=new Float32Array(${size});this.n=0;this.sum=0;this.count=0;this.phase=0;this.step=16000/sampleRate}
 process(inputs){
  const x=inputs[0][0]
  if(x)for(const v of x){
   this.sum+=v;this.count++;this.phase+=this.step
   if(this.phase>=1){this.phase-=1;this.out[this.n++]=this.sum/this.count;this.sum=this.count=0;if(this.n===${size}){this.port.postMessage(this.out.slice());this.n=0}}
  }
  return true
 }
})
registerProcessor('mix',class extends AudioWorkletProcessor{
 constructor(){super();this.all=new Map();this.step=16000/sampleRate
  this.port.onmessage=e=>{const{id,pcm}=e.data;let s=this.all.get(id);if(!s)this.all.set(id,s={q:[],at:0,have:0,run:false});s.q.push(pcm);s.have+=pcm.length;s.seen=currentTime;while(s.have>12800){s.have-=s.q.shift().length;s.at=0}}}
 process(_,outputs){
  const out=outputs[0][0]
  for(const[id,s]of this.all){
   if(!s.run){if(s.have>=1920||(s.have&&currentTime-s.seen>.12))s.run=true;else{if(!s.have&&currentTime-s.seen>5)this.all.delete(id);continue}}
   for(let i=0;i<out.length;i++){
    let a=s.q[0]
    if(!a){s.run=false;s.at=0;s.have=0;break}
    const k=s.at|0,f=s.at-k,b=k+1<a.length?a[k+1]:s.q[1]?s.q[1][0]:a[k]
    out[i]+=a[k]+(b-a[k])*f
    s.at+=this.step
    if(s.at>=a.length){s.at-=a.length;s.q.shift();s.have-=a.length}
   }
  }
  for(let i=0;i<out.length;i++)out[i]=Math.max(-1,Math.min(1,out[i]))
  return true
 }
})`
let audio,prepared
async function sound(){
 audio??=new(window.AudioContext||window.webkitAudioContext)({latencyHint:'interactive'})
 await audio.resume()
 prepared??=audio.audioWorklet.addModule(URL.createObjectURL(new Blob([worklet],{type:'text/javascript'})))
 await prepared
 return audio
}
const mic={users:new Set(),async open(use){
 mic.users.add(use)
 if(mic.node)return
 try{
  const context=await sound()
  mic.stream=await navigator.mediaDevices.getUserMedia({audio:{echoCancellation:true,noiseSuppression:true,autoGainControl:true,channelCount:1}})
  mic.source=context.createMediaStreamSource(mic.stream)
  mic.node=new AudioWorkletNode(context,'take',{numberOfOutputs:0})
  mic.node.port.onmessage=e=>{const p=pack(e.data);for(const u of mic.users)u(p)}
  mic.source.connect(mic.node)
 }catch(e){
  mic.users.delete(use)
  throw Error(e.name==='NotAllowedError'?'Allow the microphone in your browser to talk.':e.name==='NotFoundError'?'No microphone found.':'The microphone could not be opened.')
 }
},close(use){
 mic.users.delete(use)
 if(mic.users.size||!mic.node)return
 mic.source.disconnect()
 mic.stream.getTracks().forEach(t=>t.stop())
 mic.node=null
}}

const guard=()=>document.body.toggleAttribute('data-ts-keep',voice.on||record.on)
const record={on:false,frames:[],use(p){
 record.frames.push(p.slice())
 const ms=record.frames.length*40
 $('#time').textContent=clock(ms)
 const bar=el('i')
 bar.style.height=Math.max(8,p[3]/255*100)+'%'
 const w=$('#wave')
 w.append(bar)
 if(w.childElementCount>60)w.firstChild.remove()
 if(ms>=120000)record.stop(true)
},async start(){
 if(record.on)return
 record.on=true
 record.frames=[]
 $('#wave').replaceChildren()
 $('#time').textContent='0:00'
 try{await mic.open(record.use)}catch(e){record.on=false;notice(e.message,true);return}
 $('#bar').classList.add('recording')
 $('#done').focus()
 guard()
},async stop(keep){
 if(!record.on)return
 record.on=false
 mic.close(record.use)
 $('#bar').classList.remove('recording')
 guard()
 const frames=record.frames,ms=frames.length*40
 if(!keep)return
 if(ms<400)return notice('Too short. Speak a little longer.')
 const bytes=new Uint8Array(12+frames.length*packet)
 bytes.set([84,83,86,49])
 new DataView(bytes.buffer).setUint32(4,frames.length,true)
 frames.forEach((f,i)=>bytes.set(f,12+i*packet))
 const peaks=Array.from({length:44},(_,i)=>{let p=0;for(let j=frames.length*i/44|0;j<Math.max(frames.length*(i+1)/44,(frames.length*i/44|0)+1);j++)p=Math.max(p,frames[j]?.[3]||0);return Math.min(35,p/7.3|0).toString(36)}).join('')
 const blob=new Blob([bytes],{type:'application/octet-stream'}),item=say({kind:'voice',ms,peaks},URL.createObjectURL(blob))
 try{item.go({file:await put(blob,'voice.bin')})}catch(e){fail(item.cid,e.message+' Tap to remove.')}
}}
$('#talk').onclick=record.start
$('#done').onclick=()=>record.stop(true)
$('#drop').onclick=()=>record.stop(false)
addEventListener('keydown',e=>{if(e.key==='Escape')record.stop(false)})
let playing
function player(m){
 const p=el('div','player'),b=el('button','play'),w=el('div','peaks'),t=el('span','',clock(m.ms))
 b.type='button'
 b.setAttribute('aria-label','Play voice message')
 b.append(icon('play'))
 w.append(...[...m.peaks].map(c=>{const i=el('i');i.style.height=Math.max(10,parseInt(c,36)/35*100)+'%';return i}))
 let buffer,node,from=0,start=0,frame
 const paint=()=>{
  const at=node?from+audio.currentTime-start:from,k=buffer?at/buffer.duration:0
  ;[...w.children].forEach((i,n)=>i.classList.toggle('past',n/w.children.length<k))
  t.textContent=clock(node||from?at*1000:m.ms)
  if(node)frame=requestAnimationFrame(paint)
 }
 const stop=done=>{
  if(node){node.onended=null;node.stop();from=done?0:from+audio.currentTime-start;node=null}
  cancelAnimationFrame(frame)
  b.replaceChildren(icon('play'))
  b.setAttribute('aria-label','Play voice message')
  if(playing===stop)playing=null
  paint()
 }
 const play=async()=>{
  playing?.()
  playing=stop
  try{
   await sound()
   if(!buffer){
    const r=await fetch(source(m))
    if(!r.ok)throw Error()
    const bytes=new Uint8Array(await r.arrayBuffer()),n=Math.min(new DataView(bytes.buffer).getUint32(4,true),(bytes.length-12)/packet|0),pcm=new Float32Array(n*size)
    for(let i=0;i<n;i++)unpack(bytes.subarray(12+i*packet,12+(i+1)*packet),pcm,i*size)
    buffer=audio.createBuffer(1,pcm.length,16000)
    buffer.copyToChannel(pcm,0)
   }
   if(playing!==stop)return
   node=audio.createBufferSource()
   node.buffer=buffer
   node.connect(audio.destination)
   node.onended=()=>stop(true)
   start=audio.currentTime
   node.start(0,from)
   b.replaceChildren(icon('pause'))
   b.setAttribute('aria-label','Pause voice message')
   paint()
  }catch{notice('This voice message is gone.',true);stop(true)}
 }
 b.onclick=()=>node?stop():play()
 w.onclick=e=>{const r=w.getBoundingClientRect(),k=(e.clientX-r.left)/r.width,on=!!node;if(on)stop();from=Math.max(0,Math.min(.99,k))*m.ms/1000;if(on)play();else{buffer?paint():play()}}
 p.append(b,w,t)
 return p
}

const voice={on:false,mute:false,quiet:99,async join(){
 if(voice.on)return voice.leave()
 $('#join').disabled=true
 try{
  await mic.open(voice.speak)
  voice.mixer??=new AudioWorkletNode(audio,'mix',{numberOfInputs:0,outputChannelCount:[1]})
  voice.mixer.connect(audio.destination)
  voice.on=true
  voice.mute=false
  send({t:'voice',on:true})
 }catch(e){notice(e.message,true)}
 $('#join').disabled=false
 voice.show()
},leave(){
 voice.on=false
 mic.close(voice.speak)
 voice.mixer?.disconnect()
 send({t:'voice',on:false})
 voice.show()
},show(){
 document.body.classList.toggle('calling',voice.on)
 $('#join').querySelector('span').textContent=voice.on?'Leave voice':'Join voice'
 $('#mute').hidden=!voice.on
 $('#mute').setAttribute('aria-pressed',voice.mute)
 $('#mute').querySelector('span').textContent=voice.mute?'Unmute':'Mute'
 guard()
},speak(p){
 if(!voice.on||voice.mute)return
 voice.quiet=p[3]>34?0:voice.quiet+1
 if(voice.quiet>12)return
 if(socket?.readyState===1&&socket.bufferedAmount<20000)socket.send(p)
 glow(me,p[3])
},hear(data){
 if(!voice.on)return
 const bytes=new Uint8Array(data)
 if(bytes.length!==12+packet)return
 const id=String.fromCharCode(...bytes.subarray(0,12)),pcm=new Float32Array(size)
 if(id===me)return
 unpack(bytes.subarray(12),pcm,0)
 voice.mixer.port.postMessage({id,pcm},[pcm.buffer])
 voice.got=(voice.got||0)+1
 glow(id,bytes[15])
}}
const lights=new Map()
function glow(id,level){
 for(const s of document.querySelectorAll(`#stage [data-id="${id}"],#people [data-id="${id}"]`)){
  s.classList.toggle('loud',level>34)
  s.style.setProperty('--level',(level/255).toFixed(2))
 }
 clearTimeout(lights.get(id))
 lights.set(id,setTimeout(()=>{for(const s of document.querySelectorAll(`[data-id="${id}"].loud`))s.classList.remove('loud')},260))
}
$('#join').onclick=voice.join
$('#mute').onclick=()=>{voice.mute=!voice.mute;voice.show()}
$('#who').onclick=()=>{const open=document.body.classList.toggle('side');$('#who').setAttribute('aria-expanded',open)}
$('#hide').onclick=()=>{document.body.classList.remove('side');$('#who').setAttribute('aria-expanded',false)}
addEventListener('pagehide',()=>{if(voice.on)voice.leave()})
visualViewport?.addEventListener('resize',()=>{document.documentElement.style.setProperty('--view',visualViewport.height+'px');if(near())bottom()})
window.chat={voice,record}
voice.show()
load().then(connect)
