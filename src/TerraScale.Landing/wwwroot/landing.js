(()=>{
  const $=s=>document.querySelector(s), all=s=>Array.from(document.querySelectorAll(s))
  const reduced=matchMedia('(prefers-reduced-motion: reduce)')
  function menu(open){
    $('#menu').classList.toggle('open',open)
    $('#toggle').setAttribute('aria-expanded',open)
    $('#toggle').setAttribute('aria-label',open?'Close menu':'Open menu')
  }
  $('#toggle').onclick=()=>menu(!$('#menu').classList.contains('open'))
  $('#menu').onclick=()=>menu(false)
  $('.nav').addEventListener('focusout',e=>{
    if(e.relatedTarget&&!e.currentTarget.contains(e.relatedTarget))menu(false)
  })
  document.addEventListener('keydown',e=>{
    if(e.key==='Escape'&&$('#menu').classList.contains('open')){menu(false);$('#toggle').focus()}
  })
  const places={
    gru:{name:'São Paulo',coords:[-46.6,-23.5]},
    sjc:{name:'San Francisco Bay Area',coords:[-121.9,37.4]},
    iad:{name:'Ashburn, Virginia',coords:[-77.5,39.0]},
    fra:{name:'Frankfurt',coords:[8.7,50.1]}
  }
  const regions=Object.keys(places)
  const NS='http://www.w3.org/2000/svg'
  const still=()=>reduced.matches
  const E={out:'cubic-bezier(.16,1,.3,1)',io:'cubic-bezier(.65,0,.35,1)',settle:'cubic-bezier(.22,1,.36,1)'}
  const wait=n=>new Promise(resolve=>setTimeout(resolve,still()?0:n))
  const anim=(el,frames,opts)=>still()||!el?Promise.resolve():el.animate(frames,opts).finished.catch(()=>{})
  const settle=el=>{const [text,mode]=el._want;el.textContent=text;if(mode!==undefined)el.dataset.mode=mode}
  async function swap(el,text,mode){
    el._want=[text,mode]
    if(el._out)return
    if(still()||el.textContent===text){settle(el);return}
    const out=el.animate([{opacity:1},{opacity:0}],{duration:120,easing:'linear',fill:'forwards'})
    el._out=out
    await out.finished.catch(()=>{})
    el._out=null
    settle(el)
    el.animate([{opacity:0},{opacity:1}],{duration:200,easing:E.out})
    out.cancel()
  }
  async function roll(el,to){
    const from=el.textContent
    if(from===to)return
    if(still()||from.length!==to.length){el.textContent=to;return}
    el.textContent=''
    const jobs=[]
    let k=0
    for(let i=0;i<to.length;i++){
      if(from[i]===to[i]){el.append(to[i]);continue}
      const box=document.createElement('span'),col=document.createElement('span')
      box.className='dg'
      col.append(Object.assign(document.createElement('span'),{textContent:from[i]}),Object.assign(document.createElement('span'),{textContent:to[i]}))
      box.append(col)
      el.append(box)
      jobs.push(col.animate([{transform:'translateY(0)'},{transform:'translateY(-50%)'}],{duration:380,delay:k++*35,easing:E.settle,fill:'forwards'}).finished)
    }
    await Promise.all(jobs).catch(()=>{})
    el.textContent=to
  }
  const clocks=all('[data-clock]').map(el=>[el,new Intl.DateTimeFormat('en-GB',{timeZone:el.dataset.clock,hour:'2-digit',minute:'2-digit'})])
  function localTime(first){
    if(first!==true&&document.hidden)return
    for(const [el,format] of clocks){
      const t=format.format(new Date())
      if(first===true)el.textContent=t
      else if(el.textContent!==t)roll(el,t)
    }
  }
  localTime(true)
  setInterval(localTime,5000)
  document.addEventListener('visibilitychange',()=>{if(!document.hidden)localTime(true)})
  const coast=[
    '-168,65 -166,69 -156,71 -141,69 -136,69 -130,70 -124,69 -119,70 -113,68 -110,67 -106,68 -100,67 -96,69 -94,66 -91,69 -87,68 -90,65 -85,65 -82,62 -87,60 -91,58 -94,58 -95,56 -90,55 -88,53 -83,52 -82,50 -79,51 -78,54 -76,55 -77,59 -78,62 -73,62 -69,59 -66,60 -65,58 -61,56 -59,54 -56,52 -58,50 -64,50 -69,48 -65,48 -64,46 -62,47 -60,46 -64,44 -66,44 -65,46 -68,44 -70,43 -70,42 -69,41 -72,41 -74,40 -74,39 -76,38 -75,36 -76,35 -78,34 -81,31 -81,29 -80,26 -81,25 -82,26 -83,29 -85,30 -88,30 -90,29 -94,30 -97,27 -97,23 -96,19 -94,18 -91,19 -90,21 -87,21 -88,18 -88,16 -86,16 -83,15 -83,11 -82,9 -80,9 -79,10 -77,9 -77,7 -80,8 -82,8 -84,9 -86,11 -88,13 -91,14 -93,16 -96,16 -98,16 -103,19 -106,22 -108,25 -111,28 -114,31 -115,31 -112,27 -110,24 -110,23 -113,25 -115,29 -117,32 -120,34 -122,37 -124,40 -124,44 -125,48 -123,49 -126,50 -128,53 -131,55 -134,57 -137,59 -142,60 -147,61 -150,59 -153,60 -151,57 -157,55 -164,54 -159,58 -163,60 -166,63 -162,64',
    '-81,0 -80,2 -77,5 -77,8 -75,11 -72,12 -71,10 -68,12 -64,10 -61,10 -59,8 -54,5 -51,4 -50,1 -48,0 -48,-2 -44,-2 -40,-3 -38,-5 -35,-6 -35,-10 -39,-14 -39,-17 -41,-21 -44,-23 -47,-24 -49,-26 -49,-29 -52,-32 -54,-34 -57,-35 -58,-34 -57,-37 -60,-39 -62,-39 -62,-41 -65,-41 -65,-44 -68,-46 -66,-48 -69,-51 -69,-53 -66,-55 -71,-55 -74,-53 -76,-48 -75,-44 -73,-41 -74,-38 -71,-34 -71,-30 -70,-26 -70,-20 -71,-18 -76,-15 -77,-12 -80,-7 -81,-5 -80,-3',
    '-73,78 -63,81 -45,83 -28,82 -18,78 -20,72 -23,69 -32,66 -40,64 -43,60 -46,60 -49,63 -53,67 -51,69 -56,72 -59,76',
    '-81,73 -78,76 -66,72 -62,70 -64,67 -61,64 -65,63 -69,66 -72,64 -78,66 -73,69 -78,71',
    '-119,71 -115,73 -107,73 -101,71 -104,69 -112,70','-96,71 -93,76 -85,74 -86,72 -90,70','-59,48 -57,51 -54,49 -53,47 -56,47',
    '-85,22 -83,23 -80,23 -77,21 -74,20 -77,20 -81,22','-74,20 -72,20 -69,19 -68,18 -72,18','-78,18 -76,18 -77,17.5',
    '-25,66 -22,67 -19,66 -15,66 -13,65 -16,64 -22,64','-10,52 -10,54 -8,55 -6,55 -6,52 -9,51',
    '-6,50 -4,51 -5,52 -4,53 -3,54 -5,55 -6,57 -5,59 -2,58 -3,56 0,54 0,53 2,52 1,51 -2,51',
    '-10,36 -9,39 -9,43 -2,44 -1,46 -5,48 -2,49 1,50 4,52 8,54 9,57 11,57 10,54 14,54 19,54 23,55 24,58 30,60 23,60 21,62 24,65 22,66 18,63 18,60 16,58 14,56 12,56 11,59 8,58 5,60 6,63 10,64 14,68 21,70 27,71 33,69 40,69 42,67 36,66 39,64 44,66 50,68 58,69 66,68 80,73 110,72 121,70 164,67 169,60 153,59 141,55 135,47 128,42 123,39 122,31 109,21 104,12 98,16 90,22 84,18 78,7 73,16 69,23 63,25 58,26 53,27 49,30 48,29 50,26 54,24 56,26 60,23 56,18 52,16 44,13 43,16 39,21 35,29 35,32 36,36 32,36 29,37 27,39 29,41 34,42 38,41 41,42 39,45 36,45 34,44 32,46 29,46 28,43 26,41 23,41 24,38 23,37 21,37 20,40 17,43 14,45 13,45 14,43 18,41 17,40 16,40 16,38 15,38 14,41 12,42 10,44 7,44 5,43 3,43 3,42 0,40 -1,38 -4,36 -6,36 -8,37',
    '-17,15 -16,20 -13,24 -11,27 -10,30 -6,34 -5,36 -2,35 3,37 10,37 11,34 10,33 14,32 18,30 20,32 23,32 25,31 30,31 32,31 34,28 35,24 38,20 41,15 43,12 46,11 51,12 49,8 45,2 42,-1 40,-5 40,-11 41,-15 37,-18 35,-19 35,-23 33,-26 31,-30 28,-33 22,-34 19,-34 17,-31 15,-26 14,-22 12,-17 13,-12 12,-6 10,-3 9,1 10,4 6,4 5,6 1,6 -5,5 -9,5 -13,9 -15,11',
    '43,-24 44,-19 48,-15 50,-13 49,-19 46,-25','8,43 10,43 9,41','8,41 10,41 9,39 8,39','13,38 15,38 15,37',
    '-92,48 -88,49 -85,48 -87,47 -90,47','-87,46 -85,45 -86,42 -87,43','-84,46 -82,46 -81,44 -83,44'
  ]
  const project=([lon,lat])=>[400+(lon+57)*3.9,345-lat*4.15]
  const xy=p=>p.map(v=>v.toFixed(1)).join(' ')
  let grat=''
  for(let lon=-180;lon<=180;lon+=15)grat+='M'+xy(project([lon,-62]))+'L'+xy(project([lon,84]))
  for(let lat=-60;lat<=75;lat+=15)grat+='M'+xy(project([-180,lat]))+'L'+xy(project([180,lat]))
  $('#graticule').setAttribute('d',grat)
  $('#land').setAttribute('d',coast.map(ring=>'M'+ring.split(' ').map(pair=>xy(project(pair.split(',').map(Number)))).join('L')+'Z').join(''))
  for(const id of regions){
    const [x,y]=project(places[id].coords)
    const node=$('.node[data-region="'+id+'"]')
    node.style.left=x/8+'%'
    node.style.top=y/5.6+'%'
  }
  const rad=Math.PI/180
  function vector(region){
    const [x,y]=places[region].coords.map(n=>n*rad)
    return [Math.cos(y)*Math.cos(x),Math.cos(y)*Math.sin(x),Math.sin(y)]
  }
  function greatCircle(a,b){
    const start=vector(a),end=vector(b)
    const angle=Math.acos(start.reduce((sum,n,i)=>sum+n*end[i],0))
    let path=''
    for(let i=0;i<=64;i++){
      const t=i/64
      const [x,y,z]=start.map((n,j)=>n*Math.sin((1-t)*angle)+end[j]*Math.sin(t*angle))
      const p=project([Math.atan2(y,x)/rad,Math.atan2(z,Math.hypot(x,y))/rad])
      p[1]-=Math.sin(t*Math.PI)*(a==='gru'||b==='gru'?74:22)
      path+=(i?'L':'M')+xy(p)
    }
    return path
  }
  const pathEl=(d,cls,unit=true)=>{
    const p=document.createElementNS(NS,'path')
    p.setAttribute('d',d)
    if(unit)p.setAttribute('pathLength','1')
    if(cls)p.setAttribute('class',cls)
    return p
  }
  let origin='gru',seq=48220,busy=false,queued=false
  const paths={}
  function routes(duration,delay=0){
    const old=[...$('#routes').children]
    if(old.length){
      $('#leaving').append(...old)
      if(still())old.forEach(el=>el.remove())
      else old.forEach(el=>el.animate([{opacity:getComputedStyle(el).opacity},{opacity:0}],{duration:200,easing:'linear',fill:'forwards'}).finished.then(()=>el.remove(),()=>el.remove()))
    }
    const others=regions.filter(r=>r!==origin)
    others.forEach((a,i)=>others.slice(i+1).forEach(b=>{
      const quiet=pathEl(greatCircle(a,b),'arc quiet')
      $('#routes').append(quiet)
      if(duration)anim(quiet,[{opacity:0},{opacity:.52}],{duration:400,delay:delay+duration*.6,easing:E.out,fill:'backwards'})
    }))
    others.forEach((r,i)=>{
      const d=greatCircle(origin,r)
      paths[r]=d
      const haze=pathEl(d,'arc haze'),arc=pathEl(d,'arc')
      $('#routes').append(haze,arc)
      if(duration)for(const el of [haze,arc])anim(el,[{strokeDasharray:'1 1',strokeDashoffset:1},{strokeDasharray:'1 1',strokeDashoffset:0}],{duration,delay:delay+i*90,easing:E.io,fill:'backwards'})
    })
  }
  routes(520,520)
  const io=t=>t<.5?4*t*t*t:1-Math.pow(-2*t+2,3)/2
  function comet(d,duration){
    return new Promise(done=>{
      if(still()){done();return}
      const g=document.createElementNS(NS,'g')
      const measure=pathEl(d,'measure',false)
      const tails=[[.12,1.2,.16],[.06,1.8,.36],[.024,2.6,.9]].map(([len,width,alpha])=>{
        const p=pathEl(d,'tail')
        p.style.strokeWidth=width
        p.style.opacity=alpha
        return [p,len]
      })
      const glow=document.createElementNS(NS,'circle'),head=document.createElementNS(NS,'circle')
      glow.setAttribute('r',10);glow.setAttribute('class','glow')
      head.setAttribute('r',3.2);head.setAttribute('class','head')
      g.append(measure,...tails.map(t=>t[0]),glow,head)
      $('#traffic').append(g)
      const total=measure.getTotalLength(),t0=performance.now()
      let arrived=false
      const tick=now=>{
        const u=(now-t0)/duration
        const p=io(Math.min(1,u))
        const shrink=u>1?Math.min(1,(u-1)*duration/240):0
        const pt=measure.getPointAtLength(p*total)
        for(const c of [glow,head]){c.setAttribute('cx',pt.x);c.setAttribute('cy',pt.y)}
        for(const [el,len] of tails){
          const l=Math.min(len,p)*(1-shrink)
          el.style.strokeDasharray=l+' 2'
          el.style.strokeDashoffset=-(p-l)
        }
        if(u>=1&&!arrived){arrived=true;done()}
        if(shrink<1)requestAnimationFrame(tick)
        else g.animate([{opacity:1},{opacity:0}],{duration:160,fill:'forwards'}).finished.then(()=>g.remove(),()=>g.remove())
      }
      requestAnimationFrame(tick)
    })
  }
  function pulse(region,depth){
    const node=$('.node[data-region="'+region+'"]')
    anim(node.querySelector('i'),[{transform:'scale(1)'},{transform:'scale('+depth+')',offset:.3},{transform:'scale(1)'}],{duration:440,easing:E.settle})
    anim(node.querySelector('.ring'),[{transform:'scale(.6)',opacity:.6},{transform:'scale(2.4)',opacity:0}],{duration:700,easing:E.out})
  }
  const beams=$('#beams'),atlas=$('.atlas')
  let hoverRun=0,hovered=null
  function ripple(region,delay){
    anim($('.node[data-region="'+region+'"] .ring'),[{transform:'scale(.7)',opacity:.5},{transform:'scale(2.3)',opacity:0}],{duration:1100,delay,easing:E.out})
  }
  function clearBeams(){
    for(const g of [...beams.children]){
      if(still()){g.remove();continue}
      if(g.dataset.out)continue
      g.dataset.out='1'
      g.animate([{opacity:1},{opacity:0}],{duration:260,easing:'ease-out',fill:'forwards'})
      setTimeout(()=>g.remove(),300)
    }
  }
  function courier(g,d,delay){
    const measure=pathEl(d,'measure',false)
    const glow=document.createElementNS(NS,'circle'),dot=document.createElementNS(NS,'circle')
    glow.setAttribute('r',8);glow.setAttribute('class','dot-glow')
    dot.setAttribute('r',3);dot.setAttribute('class','dot')
    g.append(measure,glow,dot)
    const total=measure.getTotalLength(),travel=1500,rest=700,t0=performance.now()+delay
    const place=p=>{const pt=measure.getPointAtLength(p*total);for(const c of [glow,dot]){c.setAttribute('cx',pt.x);c.setAttribute('cy',pt.y)}}
    if(still()){place(1);return}
    place(0)
    for(const c of [glow,dot])c.style.opacity=0
    const tick=now=>{
      if(!g.isConnected||g.dataset.out)return
      const u=Math.max(0,now-t0)%(travel+rest)
      const p=io(Math.min(1,u/travel))
      place(p)
      const fade=u<120?u/120:u>travel?Math.max(0,1-(u-travel)/260):1
      dot.style.opacity=fade
      glow.style.opacity=fade*.28
      if(u>=travel&&u-16<travel)ripple(g.dataset.target,0)
      requestAnimationFrame(tick)
    }
    requestAnimationFrame(tick)
  }
  function preview(region){
    const run=++hoverRun
    clearBeams()
    if(busy)return
    const targets=region===origin?regions.filter(r=>r!==origin):[region]
    targets.forEach((t,i)=>{
      const g=document.createElementNS(NS,'g')
      g.dataset.target=t
      const base=pathEl(paths[t],'beam-base')
      g.append(base)
      beams.append(g)
      anim(base,[{strokeDasharray:'1 1',strokeDashoffset:1},{strokeDasharray:'1 1',strokeDashoffset:0}],{duration:520,delay:i*90,easing:E.io,fill:'backwards'})
      courier(g,paths[t],i*90+360)
    })
    ripple(origin,0)
  }
  function unpreview(){
    hoverRun++
    clearBeams()
  }
  all('.node').forEach(node=>{
    const on=()=>{
      if(hovered===node.dataset.region&&beams.children.length)return
      hovered=node.dataset.region
      preview(hovered)
    }
    const off=()=>{
      if(hovered!==node.dataset.region)return
      hovered=null
      unpreview()
    }
    node.addEventListener('pointerenter',on)
    node.addEventListener('focus',on)
    node.addEventListener('pointerleave',off)
    node.addEventListener('blur',off)
  })
  const state=(region,label,mode='')=>swap($('#'+region),label,mode)
  function choose(attr,handler){
    const items=all('[data-'+attr+']')
    items.forEach(button=>button.onclick=()=>{
      const value=button.dataset[attr]
      items.forEach(item=>item.setAttribute('aria-pressed',item.dataset[attr]===value))
      handler(value)
    })
  }
  choose('region',value=>{
    if(value===origin)return
    origin=value
    swap($('#replication'),'Simulated replication','')
    routes(400,40)
    pulse(origin,.86)
    regions.forEach(r=>state(r,r===origin?'Write here':'Ready',r===origin?'source':'pending'))
    $('#notice').textContent='Next simulated write from '+places[value].name
    if(hovered){
      const h=hovered
      unpreview()
      setTimeout(()=>{if(hovered===h)preview(h)},still()?0:460)
    }
  })
  const label=text=>swap($('#send span'),text)
  async function write(){
    if(busy){
      if(!queued){queued=true;label('Next write queued')}
      return
    }
    busy=true
    unpreview()
    const pickers=all('[data-region]')
    pickers.forEach(b=>b.disabled=true)
    const from=origin,receivers=regions.filter(r=>r!==from)
    seq++
    swap($('#replication'),'Simulating replication','busy')
    label('Writing…')
    $('#notice').textContent='Writing an order in '+places[from].name
    pulse(from,.72)
    state(from,'Writing','source')
    receivers.forEach(r=>state(r,'Waiting','pending'))
    await wait(240)
    state(from,'Committed','source')
    await wait(220)
    const flights=receivers.map(r=>{
      const probe=pathEl(paths[r],null,false)
      $('#traffic').append(probe)
      const length=probe.getTotalLength()
      probe.remove()
      return {r,length}
    }).sort((a,b)=>a.length-b.length)
    const longest=Math.max(...flights.map(f=>f.length))
    let first=true
    const live=()=>{
      if(!first)return
      first=false
      document.dispatchEvent(new CustomEvent('ts:write',{detail:{region:from}}))
    }
    await Promise.all(flights.map(async(f,i)=>{
      await wait(i*120)
      state(f.r,'Catching up','pending')
      await comet(paths[f.r],520+420*f.length/longest)
      pulse(f.r,.84)
      state(f.r,'Consistent','')
      live()
    }))
    live()
    await wait(380)
    swap($('#replication'),'Simulated · all regions consistent','')
    $('#notice').textContent='Simulated order committed in '+places[from].name+'. Bookmark '+from+':'+seq+'. All replicas consistent. Live query updated. Webhook delivered.'
    pickers.forEach(b=>b.disabled=false)
    busy=false
    if(queued){queued=false;await wait(260);write()}
    else{label('Simulate a write');if(hovered)preview(hovered)}
  }
  $('#send').onclick=write
  const perm=$('#perm')
  if(perm){
    const ROLES=['viewer','member','admin'],SCOPES=['read','write','admin']
    const ACTS={
      read:{say:'read orders',verb:'GET',path:'/databases/main/collections/orders/documents',ok:'200 OK'},
      write:{say:'write orders',verb:'POST',path:'/databases/main/collections/orders/documents',ok:'201 Created'},
      admin:{say:'list backups',verb:'GET',path:'/databases/main/backups',ok:'200 OK'}
    }
    const req=perm.querySelector('.perm-req'),http=perm.querySelector('.perm-http')
    const slot=k=>perm.querySelector('[data-req-'+k+']')
    const paint=(chip,on)=>{chip.setAttribute('aria-pressed',on);chip.textContent=on?chip.dataset.scope:'none'}
    function say(who,scope,on,kind,role){
      const act=ACTS[scope]
      slot('who').textContent=kind==='session'?(role==='admin'?'An ':'A ')+role+' session':who
      slot('say').textContent=(on?'can ':'cannot ')+act.say+'.'
      http.hidden=false
      slot('verb').textContent=act.verb
      slot('path').textContent=act.path
      const status=slot('status')
      status.textContent=on?act.ok:kind==='session'?'403 insufficient_role':'403 insufficient_scope'
      status.classList.toggle('warn',!on)
      anim(req,[{opacity:.4,transform:'translateY(3px)'},{opacity:1,transform:'none'}],{duration:260,easing:E.out})
    }
    perm.querySelectorAll('tbody tr').forEach(tr=>{
      const chips=[...tr.querySelectorAll('.chip')],who=tr.dataset.who,kind=tr.dataset.kind
      chips.forEach(chip=>chip.addEventListener('click',()=>{
        const scope=chip.dataset.scope
        if(kind==='session'){
          const label=tr.querySelector('[data-role]')
          let role=ROLES.indexOf(label.textContent)
          const on=chip.getAttribute('aria-pressed')==='true'
          if(scope==='write')role=on?0:Math.max(role,1)
          if(scope==='admin')role=on?1:2
          label.textContent=ROLES[role]
          chips.forEach(c=>paint(c,SCOPES.indexOf(c.dataset.scope)<=role))
          say(who,scope,chip.getAttribute('aria-pressed')==='true','session',ROLES[role])
        }else{
          const on=chip.getAttribute('aria-pressed')!=='true'
          if(!on&&chips.filter(c=>c.getAttribute('aria-pressed')==='true').length===1){
            slot('who').textContent=who
            slot('say').textContent='keeps at least one scope. Each key needs one.'
            http.hidden=true
            anim(chip,[{transform:'translateX(-3px)'},{transform:'translateX(3px)'},{transform:'none'}],{duration:240,easing:E.out})
            return
          }
          paint(chip,on)
          say(who,scope,on,'key')
        }
        anim(chip,[{transform:'scale(.92)'},{transform:'scale(1)'}],{duration:300,easing:E.settle})
      }))
    })
  }
  const fields=all('.schema li').map(li=>[li.children[1].textContent,li.children[2].textContent])
  const rules=['All fields stay in JSON. The collection has no declared field types.',$('#rule').textContent,'Declare each field, including the gift note, before saving the order.']
  choose('schema',mode=>{
    all('.schema li').forEach((li,i)=>{
      const [type,rule]=mode==='0'?['JSON','Undeclared']:mode==='2'&&i===4?['text','Declared']:fields[i]
      for(const [el,text] of [[li.children[1],type],[li.children[2],rule]]){
        if(el.textContent===text)continue
        el.textContent=text
        anim(el,[{opacity:0,transform:'translateY(4px)'},{opacity:1,transform:'none'}],{duration:260,delay:i*30,easing:E.out,fill:'backwards'})
      }
    })
    swap($('#rule'),rules[mode])
  })
})()
