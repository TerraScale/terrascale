(()=>{
  const reduced=matchMedia('(prefers-reduced-motion: reduce)')
  const still=()=>reduced.matches
  const ease=t=>t<.5?4*t*t*t:1-Math.pow(-2*t+2,3)/2
  const wait=n=>new Promise(r=>setTimeout(r,still()?0:n))
  const NS='http://www.w3.org/2000/svg'
  const esc=s=>String(s).replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]))
  const svgEl=(tag,attrs)=>{const el=document.createElementNS(NS,tag);for(const k in attrs)el.setAttribute(k,attrs[k]);return el}
  const CHECK='<svg width="12" height="12" viewBox="0 0 12 12" aria-hidden="true"><path d="M2.5 6.2l2.3 2.3 4.7-5" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>'
  function flight(fromX,fromY,toX,toY,lift,duration,onFrame){
    return new Promise(done=>{
      if(still()){onFrame(toX,toY,1);done();return}
      const cx=(fromX+toX)/2,cy=Math.min(fromY,toY)-lift,t0=performance.now()
      const tick=now=>{
        const u=Math.min(1,(now-t0)/duration),p=ease(u),q=1-p
        onFrame(q*q*fromX+2*q*p*cx+p*p*toX,q*q*fromY+2*q*p*cy+p*p*toY,u)
        if(u<1)requestAnimationFrame(tick);else done()
      }
      requestAnimationFrame(tick)
    })
  }

  const rw=document.querySelector('[data-rw]')
  if(rw){
    const NAMES={gru:'São Paulo',sjc:'Bay Area',iad:'Virginia',fra:'Frankfurt'}
    const COORDS={gru:[-46.6,-23.5],sjc:[-121.9,37.4],iad:[-77.5,39.0],fra:[8.7,50.1]}
    const project=([lon,lat])=>[400+(lon+57)*3.9,345-lat*4.15]
    const stage=rw.querySelector('.rw-stage'),trail=rw.querySelector('.rw-trail'),codeEl=rw.querySelector('[data-rw-code]')
    const card=r=>rw.querySelector('[data-rw-region="'+r+'"]')
    const ids=['gru','sjc','iad','fra']
    let src='gru',seq=48221,reader='fra',busy=false,armed=false,tick=0
    const order=()=>'ord_'+seq,mark=()=>src+':'+seq
    const land=document.getElementById('land'),grat=document.getElementById('graticule')
    for(const r of ids){
      const svg=card(r).querySelector('.rw-map'),[x,y]=project(COORDS[r])
      svg.setAttribute('viewBox',(x-150)+' '+(y-46)+' 300 92')
      if(grat)svg.append(svgEl('path',{class:'m-grat',d:grat.getAttribute('d')||''}))
      if(land)svg.append(svgEl('path',{class:'m-land',d:land.getAttribute('d')||'','fill-rule':'evenodd'}))
      svg.append(svgEl('circle',{class:'m-ring',cx:x,cy:y,r:7}),svgEl('circle',{class:'m-pin',cx:x,cy:y,r:3.2}))
    }
    const ping=r=>{
      const ring=card(r).querySelector('.m-ring')
      if(!still())ring.animate([{transform:'scale(.6)',strokeOpacity:.9},{transform:'scale(2.6)',strokeOpacity:0}],{duration:900,easing:'cubic-bezier(.16,1,.3,1)'})
    }
    const GRIP='<svg width="18" height="18" viewBox="0 0 18 18" aria-hidden="true"><g fill="currentColor"><circle cx="6.5" cy="4.5" r="1.3"/><circle cx="11.5" cy="4.5" r="1.3"/><circle cx="6.5" cy="9" r="1.3"/><circle cx="11.5" cy="9" r="1.3"/><circle cx="6.5" cy="13.5" r="1.3"/><circle cx="11.5" cy="13.5" r="1.3"/></g></svg>'
    const views={
      source:r=>'<div class="rw-req"><span><b>POST</b> /orders</span><em>201 Created</em></div><div class="rw-hdr"><span>X-TerraScale-Bookmark</span><code>'+mark()+'</code></div><p class="rw-state rw-gap">Write committed in '+NAMES[r]+'</p><button type="button" class="rw-chip" aria-pressed="false" aria-label="Pick up '+order()+' to read it in another region">'+GRIP+'<span><b>'+order()+'</b><small>total_amount 100</small></span><em>open</em></button><p class="rw-hint">Drag the order to another region, or click it and pick one.</p>',
      idle:r=>'<button type="button" class="rw-drop" data-rw-read="'+r+'"><b>Read in '+NAMES[r]+'</b><span>Drop the order here to read it with its bookmark</span></button><div class="rw-foot"><button type="button" class="rw-src" data-rw-write="'+r+'">Write from '+NAMES[r]+'</button></div>',
      wait:r=>'<div class="rw-wait"><p class="rw-state">Waiting for '+mark()+'</p><div class="rw-bar"><i></i></div></div>',
      read:r=>'<div class="rw-req"><span><b>GET</b> /orders/'+order()+'</span><em>200 OK</em></div><div class="rw-hdr"><span>X-TerraScale-Bookmark</span><code>'+mark()+'</code></div><pre class="rw-json">{\n  <b>"id"</b>: "'+order()+'",\n  <b>"status"</b>: <em>"open"</em>,\n  <b>"total_amount"</b>: 100\n}</pre><div class="rw-foot"><button type="button" class="rw-src" data-rw-write="'+r+'">Write from '+NAMES[r]+'</button><span class="rw-tag">'+CHECK+'Consistent</span></div>'
    }
    const show=(r,state)=>{const c=card(r);c.dataset.state=state;c.querySelector('.rw-body').innerHTML=views[state](r)}
    const code=()=>{
      codeEl.innerHTML='<span class="t-k">const</span> order = <span class="t-k">await</span> <span class="t-r">'+reader+'</span>.db(<span class="t-s">\'main\'</span>).collection(<span class="t-s">\'orders\'</span>).get(<span class="t-s">\''+order()+'\'</span>, { headers: { <span class="t-s">\'x-terrascale-bookmark\'</span>: <span class="t-r">\''+mark()+'\'</span> } })'
      if(!still())codeEl.querySelectorAll('.t-r').forEach(el=>{el.classList.remove('flash');void el.offsetWidth;el.classList.add('flash')})
    }
    rw.querySelector('[data-rw-order]').textContent=order()
    const render=()=>{
      rw.querySelector('[data-rw-order]').textContent=order()
      for(const r of ids)show(r,r===src?'source':r===reader?'read':'idle')
      code()
    }
    render()
    const targets=on=>ids.forEach(r=>card(r).classList.toggle('is-target',on&&r!==src))
    const disarm=()=>{armed=false;targets(false);const chip=rw.querySelector('.rw-chip');if(chip)chip.setAttribute('aria-pressed','false')}
    function ghostOf(chip){
      const g=chip.cloneNode(true),b=chip.getBoundingClientRect()
      g.classList.add('rw-ghost');g.removeAttribute('aria-label');g.setAttribute('aria-hidden','true');g.tabIndex=-1
      g.style.width=b.width+'px';document.body.append(g)
      return g
    }
    async function readIn(r,fromRect){
      if(busy||r===src)return
      busy=true;tick++;disarm()
      const chip=rw.querySelector('.rw-chip'),drop=card(r).querySelector('.rw-drop')||card(r).querySelector('.rw-body')
      const from=fromRect||chip.getBoundingClientRect(),to=drop.getBoundingClientRect(),s=stage.getBoundingClientRect()
      const g=ghostOf(chip),w=from.width,h=from.height
      const fx=from.left,fy=from.top,tx=to.left+to.width/2-w/2,ty=to.top+to.height/2-h/2
      trail.setAttribute('d','M'+(fx+w/2-s.left)+' '+(fy+h/2-s.top)+' Q'+((fx+tx)/2+w/2-s.left)+' '+(Math.min(fy,ty)-70+h/2-s.top)+' '+(tx+w/2-s.left)+' '+(ty+h/2-s.top))
      if(!still())trail.animate([{opacity:0,strokeDashoffset:0},{opacity:.85,offset:.3},{opacity:0,strokeDashoffset:-40}],{duration:900,easing:'ease-out'})
      await flight(fx,fy,tx,ty,70,620,(x,y,u)=>{g.style.transform='translate('+x+'px,'+y+'px) scale('+(1-.08*Math.sin(u*Math.PI))+')'})
      if(!still())await g.animate([{opacity:1,transform:g.style.transform},{opacity:0,transform:g.style.transform+' scale(.7)'}],{duration:180,easing:'ease-in',fill:'forwards'}).finished.catch(()=>{})
      g.remove()
      const prev=reader
      reader=r
      if(prev!==r&&prev!==src)show(prev,'idle')
      show(r,'wait')
      code()
      await wait(640)
      show(r,'read');ping(r)
      busy=false
    }
    async function writeFrom(r){
      if(busy||r===src)return
      const t=++tick;disarm()
      src=r;seq++
      if(reader===src)reader=ids.find(x=>x!==src)
      for(const x of ids)show(x,x===src?'source':x===reader?'wait':'idle')
      rw.querySelector('[data-rw-order]').textContent=order()
      code();ping(r)
      const chip=rw.querySelector('.rw-chip');if(chip)chip.focus({preventScroll:true})
      await wait(640)
      if(t===tick){show(reader,'read');ping(reader)}
    }
    let copyTimer
    rw.addEventListener('click',async e=>{
      const t=e.target.closest('button');if(!t||!rw.contains(t))return
      if(t.dataset.rwRead){readIn(t.dataset.rwRead);return}
      if(t.dataset.rwWrite){writeFrom(t.dataset.rwWrite);return}
      if(t.hasAttribute('data-rw-copy')){
        clearTimeout(copyTimer)
        t.disabled=true
        try{
          await navigator.clipboard.writeText(codeEl.textContent)
          t.textContent='Copied'
        }catch{
          t.textContent='Copy failed'
        }finally{
          t.disabled=false
          copyTimer=setTimeout(()=>t.textContent='Copy',2000)
        }
        return
      }
      if(t.classList.contains('rw-chip')){
        if(t._dragged){t._dragged=false;return}
        if(busy)return
        armed=!armed;t.setAttribute('aria-pressed',armed);targets(armed)
        if(armed){const first=rw.querySelector('.is-target .rw-drop');if(first&&e.detail===0)first.focus()}
      }
    })
    document.addEventListener('keydown',e=>{if(e.key==='Escape'&&armed)disarm()})
    rw.addEventListener('pointerdown',e=>{
      const chip=e.target.closest('.rw-chip');if(!chip||busy||e.button!==0)return
      const b=chip.getBoundingClientRect(),ox=e.clientX-b.left,oy=e.clientY-b.top,sx=e.clientX,sy=e.clientY
      let g=null,over=null
      const hit=(x,y)=>ids.find(r=>{if(r===src)return false;const c=card(r).getBoundingClientRect();return x>=c.left&&x<=c.right&&y>=c.top&&y<=c.bottom})
      const move=ev=>{
        if(!g){
          if(Math.hypot(ev.clientX-sx,ev.clientY-sy)<6)return
          g=ghostOf(chip);chip.style.opacity='.35';targets(true)
        }
        g.style.transform='translate('+(ev.clientX-ox)+'px,'+(ev.clientY-oy)+'px) rotate(-1.5deg)'
        const h=hit(ev.clientX,ev.clientY)
        if(h!==over){if(over)card(over).classList.remove('is-over');over=h;if(over)card(over).classList.add('is-over')}
      }
      const up=async ev=>{
        removeEventListener('pointermove',move);removeEventListener('pointerup',up);removeEventListener('pointercancel',up)
        if(!g)return
        chip._dragged=true;setTimeout(()=>chip._dragged=false,50)
        if(over)card(over).classList.remove('is-over')
        const r=g.getBoundingClientRect(),gx=ev.clientX-ox,gy=ev.clientY-oy
        const drop=over
        g.remove();chip.style.opacity=''
        if(drop){readIn(drop,{left:gx,top:gy,width:r.width,height:r.height});return}
        targets(false)
        const back=ghostOf(chip)
        await flight(gx,gy,b.left,b.top,0,260,(x,y)=>{back.style.transform='translate('+x+'px,'+y+'px)'})
        back.remove()
      }
      addEventListener('pointermove',move);addEventListener('pointerup',up);addEventListener('pointercancel',up)
    })
  }

  const lv=document.querySelector('[data-lv]')
  if(lv){
    const K=[0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2]
    function sha256(bytes){
      const l=bytes.length,n=((l+9+63)>>6)<<6,m=new Uint8Array(n);m.set(bytes);m[l]=0x80
      const dv=new DataView(m.buffer);dv.setUint32(n-4,l*8>>>0);dv.setUint32(n-8,Math.floor(l/0x20000000))
      const H=[0x6a09e667,0xbb67ae85,0x3c6ef372,0xa54ff53a,0x510e527f,0x9b05688c,0x1f83d9ab,0x5be0cd19],W=new Uint32Array(64)
      const rot=(x,r)=>(x>>>r)|(x<<(32-r))
      for(let o=0;o<n;o+=64){
        for(let i=0;i<16;i++)W[i]=dv.getUint32(o+i*4)
        for(let i=16;i<64;i++){const a=W[i-15],b=W[i-2];W[i]=(W[i-16]+(rot(a,7)^rot(a,18)^(a>>>3))+W[i-7]+(rot(b,17)^rot(b,19)^(b>>>10)))>>>0}
        let [a,b,c,d,e,f,g,h]=H
        for(let i=0;i<64;i++){
          const t1=(h+(rot(e,6)^rot(e,11)^rot(e,25))+((e&f)^(~e&g))+K[i]+W[i])>>>0,t2=((rot(a,2)^rot(a,13)^rot(a,22))+((a&b)^(a&c)^(b&c)))>>>0
          h=g;g=f;f=e;e=(d+t1)>>>0;d=c;c=b;b=a;a=(t1+t2)>>>0
        }
        H[0]=(H[0]+a)>>>0;H[1]=(H[1]+b)>>>0;H[2]=(H[2]+c)>>>0;H[3]=(H[3]+d)>>>0;H[4]=(H[4]+e)>>>0;H[5]=(H[5]+f)>>>0;H[6]=(H[6]+g)>>>0;H[7]=(H[7]+h)>>>0
      }
      const out=new Uint8Array(32),ov=new DataView(out.buffer);H.forEach((v,i)=>ov.setUint32(i*4,v));return out
    }
    const enc=new TextEncoder()
    function hmac(key,msg){
      let k=enc.encode(key);if(k.length>64)k=sha256(k)
      const pad=new Uint8Array(64);pad.set(k)
      const inner=new Uint8Array(64+msg.length),outer=new Uint8Array(96)
      for(let i=0;i<64;i++){inner[i]=pad[i]^0x36;outer[i]=pad[i]^0x5c}
      inner.set(enc.encode(msg),64);outer.set(sha256(inner),64)
      return [...sha256(outer)].map(b=>b.toString(16).padStart(2,'0')).join('')
    }
    const SECRET='whsec_landing_demo'
    const ULID='0123456789ABCDEFGHJKMNPQRSTVWXYZ'
    const ulid=()=>'01JF'+Array.from({length:12},()=>ULID[Math.floor(Math.random()*32)]).join('')
    const project='01JF'+'7Q2M4X9KBD'
    const list=lv.querySelector('[data-lv-list]'),log=lv.querySelector('[data-lv-log]'),frame=lv.querySelector('[data-lv-frame]')
    const pop=lv.querySelector('[data-lv-pop]'),live=lv.querySelector('.lv-live'),core=lv.querySelector('.lv-core'),hub=lv.querySelector('.lv-hub')
    const phone=lv.querySelector('.lv-phone'),server=lv.querySelector('.lv-server')
    const btn=a=>lv.querySelector('[data-lv-act="'+a+'"]')
    const AMOUNTS=[100,64,250,38,120,75]
    let next=50120,orders=[{id:'ord_50119',amt:42,status:'open'},{id:'ord_50118',amt:100,status:'open'},{id:'ord_50117',amt:64,status:'paid'},{id:'ord_50116',amt:250,status:'paid'}],busy=false
    const deliveries=[]
    const rowHtml=o=>'<b>'+o.id+'</b><small>total_amount</small><span class="amt">'+o.amt+'<span class="lv-pill'+(o.status==='paid'?' paid':'')+'">'+o.status+'</span></span>'
    const rowEl=o=>{const li=document.createElement('li');li.className='lv-row';li.dataset.id=o.id;li.innerHTML=rowHtml(o);return li}
    orders.forEach(o=>list.append(rowEl(o)))
    const clock=force=>{if(!force&&document.hidden)return;const d=new Date();lv.querySelector('[data-lv-clock]').textContent=d.getHours()+':'+String(d.getMinutes()).padStart(2,'0')}
    clock(true);setInterval(()=>clock(false),30000)
    document.addEventListener('visibilitychange',()=>{if(!document.hidden)clock(true)})
    const sync=()=>{
      const open=[...orders].reverse().find(o=>o.status==='open')
      const u=btn('update'),d=btn('delete')
      u.disabled=!open||busy;u.lastChild.textContent=open?'Mark '+open.id+' paid':'No open orders'
      d.disabled=!orders.length||busy;d.lastChild.textContent=orders.length?'Cancel '+orders[0].id:'No orders to cancel'
      btn('insert').disabled=busy
    }
    sync()
    function wires(){
      if(getComputedStyle(core).display==='none')return null
      const h=hub.getBoundingClientRect(),c=core.getBoundingClientRect(),p=phone.getBoundingClientRect(),s=server.getBoundingClientRect(),L=lv.getBoundingClientRect()
      const cy=c.top+c.height/2-h.top,py=p.top+p.height*.36-h.top,sy=s.top+s.height*.36-h.top
      const a=[c.left-h.left,cy],b=[p.right-h.left-4,py],x=[c.right-h.left,cy],y=[s.left-h.left+4,sy]
      const curve=(m,n)=>'M'+m[0]+' '+m[1]+' C'+((m[0]+n[0])/2)+' '+m[1]+' '+((m[0]+n[0])/2)+' '+n[1]+' '+n[0]+' '+n[1]
      lv.querySelector('[data-lv-wire="phone"]').setAttribute('d',curve(a,b))
      lv.querySelector('[data-lv-wire="server"]').setAttribute('d',curve(x,y))
      const off=[h.left-L.left,h.top-L.top]
      return {phone:[a,b],server:[x,y],off}
    }
    wires();addEventListener('resize',wires)
    async function packet(kind,label,to,delay){
      const w=wires();if(!w||still())return
      await wait(delay)
      const [m,n]=w[to],el=document.createElement('span')
      el.className='lv-pkt k-'+kind;el.textContent=label;el.setAttribute('aria-hidden','true');lv.append(el)
      const bw=el.offsetWidth,bh=el.offsetHeight,cxm=(m[0]+n[0])/2,t0=performance.now(),dur=640
      await new Promise(done=>{
        const tick=now=>{
          const u=Math.min(1,(now-t0)/dur),p=ease(u),q=1-p
          const x=q*q*q*m[0]+3*q*q*p*cxm+3*q*p*p*cxm+p*p*p*n[0],y=q*q*q*m[1]+3*q*q*p*m[1]+3*q*p*p*n[1]+p*p*p*n[1]
          el.style.transform='translate('+(x+w.off[0]-bw/2)+'px,'+(y+w.off[1]-bh/2)+'px) scale('+(u<.12?.6+u*3.3:u>.88?1-(u-.88)*3:1)+')'
          el.style.opacity=u<.1?u*10:u>.9?(1-u)*10:1
          if(u<1)requestAnimationFrame(tick);else done()
        }
        requestAnimationFrame(tick)
      })
      el.remove()
    }
    const grow=li=>{if(still())return;const h=li.offsetHeight;li.animate([{height:'0px',opacity:0,paddingTop:'0px',paddingBottom:'0px',transform:'scale(.96)'},{height:h+'px',opacity:1,paddingTop:'11px',paddingBottom:'11px',transform:'scale(1)'}],{duration:420,easing:'cubic-bezier(.16,1,.3,1)'})}
    const shrink=async li=>{
      li.classList.add('flash-rm')
      if(!still()){
        const h=li.offsetHeight
        await li.animate([{height:h+'px',opacity:.5},{height:'0px',opacity:0,paddingTop:'0px',paddingBottom:'0px',marginTop:'-8px',transform:'scale(.96)'}],{duration:380,delay:220,easing:'cubic-bezier(.65,0,.35,1)',fill:'forwards'}).finished.catch(()=>{})
      }
      li.remove()
    }
    const flash=(li,cls)=>{li.classList.add(cls);setTimeout(()=>li.classList.remove(cls),still()?0:1100)}
    const tickLive=()=>{live.classList.remove('tick');void live.offsetWidth;live.classList.add('tick')}
    const empty=()=>{const e=list.querySelector('.lv-empty');if(!orders.length&&!e){const p=document.createElement('li');p.className='lv-empty';p.textContent='No orders yet. Insert one.';list.append(p)}else if(orders.length&&e)e.remove()}
    function applyPhone(change){
      tickLive()
      if(change.kind==='put'){
        const li=rowEl(change.order);list.prepend(li);grow(li);flash(li,'flash-put')
        if(change.dropped){const old=list.querySelector('[data-id="'+change.dropped+'"]');if(old)shrink(old)}
      }else if(change.kind==='chg'){
        const li=list.querySelector('[data-id="'+change.order.id+'"]')
        if(li){
          const pill=li.querySelector('.lv-pill')
          if(!still())pill.animate([{opacity:0,transform:'translateY(4px)'},{opacity:1,transform:'none'}],{duration:320,easing:'cubic-bezier(.16,1,.3,1)'})
          pill.textContent='paid';pill.classList.add('paid');flash(li,'flash-chg')
        }
      }else{
        const li=list.querySelector('[data-id="'+change.order.id+'"]');if(li)shrink(li)
      }
      frame.textContent=change.frame
      setTimeout(empty,still()?0:620)
    }
    const fmtTime=d=>[d.getHours(),d.getMinutes(),d.getSeconds()].map(v=>String(v).padStart(2,'0')).join(':')
    function deliver(type,o,at){
      const now=at||new Date(),t=Math.floor(now.getTime()/1000)
      const data={database:'main',collection:'orders',documentId:o.id}
      if(type!=='document.deleted')data.document={status:o.status,total_amount:o.amt}
      data.truncated=false
      const body=JSON.stringify({id:'evt_'+ulid(),type,projectId:project,createdAt:now.toISOString().replace(/\.\d+Z$/,'+00:00'),data},null,2)
      const d={type,id:o.id,time:fmtTime(now),t,body,delivery:'dlv_'+ulid(),sig:hmac(SECRET,t+'.'+body)}
      deliveries.unshift(d)
      const li=document.createElement('li'),b=document.createElement('button')
      b.type='button';b.setAttribute('aria-expanded','false');b.setAttribute('aria-haspopup','dialog');b.dataset.delivery=d.delivery
      b.innerHTML='<time>'+d.time+'</time><code>'+type+'<small>'+o.id+'</small></code><span class="lv-ok wait">Verifying</span>'
      li.append(b);log.prepend(li)
      setTimeout(()=>{
        const ok=hmac(SECRET,d.t+'.'+d.body)===d.sig
        const s=b.querySelector('.lv-ok');s.classList.toggle('wait',!ok);s.innerHTML=ok?CHECK+'Verified':'Signature mismatch'
      },still()?0:360)
      while(log.children.length>12)log.lastChild.remove()
    }
    function openPop(button){
      const d=deliveries.find(x=>x.delivery===button.dataset.delivery);if(!d)return
      log.querySelectorAll('button[aria-expanded=true]').forEach(b=>b.setAttribute('aria-expanded','false'))
      button.setAttribute('aria-expanded','true')
      pop.querySelector('[data-lv-pop-title]').textContent=d.type+' · '+d.id
      pop.querySelector('[data-lv-heads]').innerHTML=[['X-TerraScale-Event',d.type],['X-TerraScale-Delivery',d.delivery],['X-TerraScale-Signature','t='+d.t+',v1='+d.sig,'sig'],['User-Agent','TerraScale-Webhooks/1.0']].map(([k,v,c])=>'<dt>'+k+'</dt><dd'+(c?' class="'+c+'"':'')+'>'+esc(v)+'</dd>').join('')
      pop.querySelector('[data-lv-body]').innerHTML=esc(d.body).replace(/(&quot;[a-zA-Z]+&quot;)(:)/g,'<b>$1</b>$2').replace(/: (&quot;(?:open|paid)&quot;)/g,': <em>$1</em>')
      let check=pop.querySelector('.lv-check');if(!check){check=document.createElement('p');check.className='lv-check';pop.append(check)}
      check.innerHTML=CHECK+'v1 matches the HMAC-SHA256 of {t}.{raw body}'
      pop.hidden=false
      pop._from=button
      pop.querySelector('[data-lv-close]').focus({preventScroll:true})
    }
    const closePop=()=>{if(pop.hidden)return;pop.hidden=true;const f=pop._from;if(f){f.setAttribute('aria-expanded','false');f.focus({preventScroll:true})}}
    log.addEventListener('click',e=>{const b=e.target.closest('button');if(b)b.getAttribute('aria-expanded')==='true'?closePop():openPop(b)})
    pop.querySelector('[data-lv-close]').onclick=closePop
    document.addEventListener('keydown',e=>{if(e.key==='Escape')closePop()})
    document.addEventListener('pointerdown',e=>{if(!pop.hidden&&!pop.contains(e.target)&&!e.target.closest('.lv-log button'))closePop()})
    async function act(kind){
      if(busy)return
      let change,type,o
      if(kind==='insert'){
        o={id:'ord_'+next++,amt:AMOUNTS[next%AMOUNTS.length],status:'open'}
        orders.unshift(o)
        let dropped=null
        if(orders.length>5)dropped=orders.pop().id
        change={kind:'put',order:o,dropped,frame:'put '+o.id+(dropped?' · rm '+dropped:'')};type='document.created'
      }else if(kind==='update'){
        o=[...orders].reverse().find(x=>x.status==='open');if(!o)return
        o.status='paid';change={kind:'chg',order:o,frame:'chg '+o.id+' · status'};type='document.updated'
      }else{
        o=orders.shift();if(!o)return
        change={kind:'rm',order:o,frame:'rm '+o.id};type='document.deleted'
      }
      busy=true;sync()
      if(!still()){core.classList.remove('beat');void core.offsetWidth;core.classList.add('beat')}
      await Promise.all([
        packet(change.kind,change.kind,'phone',0).then(()=>applyPhone(change)),
        packet(change.kind,type,'server',140).then(()=>deliver(type,o))
      ])
      await wait(220)
      busy=false;sync()
    }
    lv.querySelectorAll('[data-lv-act]').forEach(b=>b.addEventListener('click',()=>act(b.dataset.lvAct)))
    const ago=s=>new Date(Date.now()-s*1000)
    deliver('document.created',{id:'ord_50117',amt:64,status:'open'},ago(412))
    deliver('document.created',{id:'ord_50118',amt:100,status:'open'},ago(301))
    deliver('document.updated',orders[2],ago(188))
    deliver('document.created',orders[0],ago(57))
    document.addEventListener('ts:write',()=>{if(!busy)act('insert')})
  }
})()
