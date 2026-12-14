(()=>{
  const root=document.getElementById('read-calculator')
  if(!root)return
  const section=document.getElementById('pricing')
  const reduce=matchMedia('(prefers-reduced-motion: reduce)')
  const dollars=new Intl.NumberFormat('en-US',{style:'currency',currency:'USD'})
  const money=cents=>dollars.format(cents/100)
  const count=n=>Math.round(n).toLocaleString('en-US')
  const ease=t=>t<.5?4*t*t*t:1-Math.pow(-2*t+2,3)/2
  const fields=Array.from(root.querySelectorAll('.pl-num'))
  const ranges=Array.from(root.querySelectorAll('.pl-range'))
  const seg=root.querySelector('.pl-seg'),pill=seg.querySelector('i'),picks=Array.from(seg.querySelectorAll('button'))
  const num=v=>v===undefined||v===''?undefined:Number(v)
  const PLANS=picks.filter(b=>b.dataset.pick).map(b=>({value:b.dataset.pick,text:b.textContent.trim(),base:num(b.dataset.base),bytes:num(b.dataset.bytes),included:num(b.dataset.included),rate:num(b.dataset.rate),storage:num(b.dataset.storage)}))
  const out=k=>root.querySelector('[data-result="'+k+'"]')
  const tiers=Array.from(section.querySelectorAll('.pl-tier'))
  let picked=''
  let interacted=false
  const tweens=new Map()
  function tween(el,to,fmt){
    const prev=tweens.get(el)
    const from=prev?prev.value:to
    if(prev&&prev.raf)cancelAnimationFrame(prev.raf)
    const state={value:from,target:to,raf:0}
    tweens.set(el,state)
    if(reduce.matches||from===to||!isFinite(from)){state.value=to;el.textContent=fmt(to);return}
    const t0=performance.now(),dur=420
    const step=now=>{
      const u=Math.min(1,(now-t0)/dur)
      state.value=from+(to-from)*ease(u)
      el.textContent=fmt(u===1?to:state.value)
      if(u<1)state.raf=requestAnimationFrame(step)
    }
    state.raf=requestAnimationFrame(step)
  }
  function settle(el,text){
    const prev=tweens.get(el)
    if(prev&&prev.raf)cancelAnimationFrame(prev.raf)
    tweens.set(el,{value:NaN,raf:0})
    el.textContent=text
  }
  function quote(plan,requests,storage){
    const {base,bytes,included,rate,storage:storageRate}=plan
    const enterprise=plan.value==='enterprise'
    const extra=enterprise?requests:Math.max(0,requests-Number(included))
    if(Number(bytes)>=0&&storage*1073741824>Number(bytes)){
      return {plan,error:'Storage exceeds this plan’s limit. Reduce storage or choose a larger plan.'}
    }
    if(extra&&!enterprise&&plan.value!=='pro'){
      return {plan,error:'This plan has a fixed monthly limit on database operations. Upgrade to Pro for extra operations.'}
    }
    if((enterprise&&!storageRate)||(extra&&!rate)){
      return {plan,error:'Usage rates unavailable. Check plan pricing before estimating.'}
    }
    const requestMicrocents=extra*Number(rate||0)
    const storageMicrocents=Math.round(storage*100)*Number(storageRate||0)*10000
    if(!enterprise&&requestMicrocents>100000*1000000){
      return {plan,error:'This exceeds the $1,000 monthly Pro spending cap. Contact sales about Enterprise.'}
    }
    const cents=Number(base)+Math.round((requestMicrocents+storageMicrocents)/1000000)
    const lines=[money(base)+' base']
    if(enterprise||extra)lines.push(money(requestMicrocents/1000000)+' for database operations')
    lines.push(enterprise?money(storageMicrocents/1000000)+' storage':'storage included')
    const note=extra&&!enterprise?' Requires an opt-in Pro cap of at least '+money(Math.ceil(requestMicrocents/1000000))+' this UTC month.':''
    return {plan,cents,detail:lines.join(' + ')+'.'+note}
  }
  const spans=new Map(ranges.map(r=>{const f=document.getElementById(r.dataset.for);return [r,{f,min:Number(f.min),max:Number(f.max),dec:f.step==='0.01'}]}))
  function toPos(r,v){
    const {min,max}=spans.get(r)
    if(v<=min)return 0
    const lo=Math.log10(Math.max(min,.01)+1),hi=Math.log10(max+1)
    return Math.round(Math.min(1,Math.max(0,(Math.log10(v+1)-lo)/(hi-lo)))*1000)
  }
  function fromPos(r,pos){
    const {min,max,dec}=spans.get(r)
    if(pos<=0)return min
    const lo=Math.log10(Math.max(min,.01)+1),hi=Math.log10(max+1)
    const raw=Math.pow(10,lo+(hi-lo)*pos/1000)-1
    const mag=Math.pow(10,Math.max(0,Math.floor(Math.log10(Math.max(raw,1)))-1))
    const v=dec&&raw<10?Math.round(raw*100)/100:Math.round(raw/mag)*mag
    return Math.min(max,Math.max(min,v))
  }
  function paint(r){
    const pos=Number(r.value)
    r.style.setProperty('--p',pos/10+'%')
  }
  ranges.forEach(r=>{
    const {f}=spans.get(r)
    r.value=toPos(r,f.valueAsNumber||0);paint(r)
    r.addEventListener('input',()=>{interacted=true;f.value=fromPos(r,Number(r.value));paint(r);update()})
    f.addEventListener('input',()=>{interacted=true;if(f.validity.valid){r.value=toPos(r,f.valueAsNumber);paint(r)}update()})
  })
  function movePill(btn,instant){
    if(getComputedStyle(pill).display==='none')return
    const box=seg.getBoundingClientRect(),b=btn.getBoundingClientRect()
    const prev=pill.style.transition
    if(instant)pill.style.transition='none'
    pill.style.width=b.width+'px'
    pill.style.transform='translateX('+(b.left-box.left)+'px)'
    if(instant){pill.offsetWidth;pill.style.transition=prev}
  }
  picks.forEach((btn,i)=>{
    btn.addEventListener('click',()=>{
      interacted=true
      picked=btn.dataset.pick
      picks.forEach(b=>{const on=b===btn;b.setAttribute('aria-checked',on);b.tabIndex=on?0:-1})
      movePill(btn)
      update()
    })
    btn.addEventListener('keydown',e=>{
      const n=picks.length,to={ArrowRight:(i+1)%n,ArrowDown:(i+1)%n,ArrowLeft:(i+n-1)%n,ArrowUp:(i+n-1)%n,Home:0,End:n-1}[e.key]
      if(to===undefined)return
      e.preventDefault();picks[to].focus();picks[to].click()
    })
    btn.tabIndex=i===0?0:-1
  })
  addEventListener('resize',()=>movePill(picks.find(b=>b.getAttribute('aria-checked')==='true'),true))
  const gaugeEl=root.querySelector('.pl-gauge'),gMiss=gaugeEl.querySelector('.pl-g-miss'),gHits=gaugeEl.querySelector('.pl-g-hits'),gTip=gaugeEl.querySelector('.pl-g-tip')
  const pct=v=>v>0&&v<.1?'<0.1%':(Math.floor(v*10)/10)+'%'
  let gNow=null,gRaf=0,lastCents=null
  function drawGauge(m){
    const gap=m>0&&m<100?2.6:0
    gMiss.style.strokeDasharray=m+' 200'
    gMiss.style.opacity=m>0?1:0
    gHits.style.strokeDasharray=Math.max(0,100-m-gap)+' 200'
    gHits.style.strokeDashoffset=-(m+gap)
    gHits.style.opacity=m<100?1:0
    const a=Math.PI*(1-m/100)
    gTip.setAttribute('cx',(110+92*Math.cos(a)).toFixed(2))
    gTip.setAttribute('cy',(110-92*Math.sin(a)).toFixed(2))
  }
  function gauge(m,empty){
    gaugeEl.classList.toggle('is-empty',empty)
    cancelAnimationFrame(gRaf)
    const from=gNow,t0=performance.now(),dur=720
    if(reduce.matches||from===null||from===m){gNow=m;drawGauge(m);return}
    const step=now=>{
      const u=Math.min(1,(now-t0)/dur)
      gNow=from+(m-from)*ease(u)
      drawGauge(gNow)
      if(u<1)gRaf=requestAnimationFrame(step)
    }
    gRaf=requestAnimationFrame(step)
  }
  const use=root.querySelector('.pl-use'),useBar=use.querySelector('b')
  function fit(result){
    tiers.forEach(t=>{
      const on=interacted&&!!result&&!result.error&&t.dataset.plan===result.plan.value
      const was=t.classList.contains('is-fit')
      t.classList.toggle('is-fit',on)
      if(on&&!was&&!reduce.matches){t.classList.remove('sheen');void t.offsetWidth;t.classList.add('sheen')}
      const label=t.querySelector('.pl-fit')
      label.textContent=on?(picked?'Your estimate: ':'Lowest price for your estimate: ')+money(result.cents):''
    })
  }
  tiers.forEach(t=>t.addEventListener('animationend',e=>{if(e.animationName==='sheen')t.classList.remove('sheen')}))
  function update(){
    const invalid=fields.find(input=>!input.validity.valid)
    if(invalid){
      for(const k of ['misses','hits','total','bill','share'])settle(out(k),'—')
      out('plan').textContent=''
      const d=out('detail');d.textContent=invalid.labels[0].textContent.trim()+': '+invalid.validationMessage;d.classList.add('is-error')
      gauge(0,true);lastCents=null;use.hidden=true;fit(null)
      return
    }
    const v=Object.fromEntries(fields.map(input=>[input.name,input.valueAsNumber]))
    const misses=Math.min(v.reads,v.queries*v.locations*v.fills)
    const total=misses+v.other
    tween(out('misses'),misses,count)
    tween(out('hits'),v.reads-misses,count)
    tween(out('total'),total,count)
    gauge(v.reads>0?Math.max(misses/v.reads*100,misses?.8:0):0,v.reads<=0)
    if(v.reads>0)tween(out('share'),(v.reads-misses)/v.reads*100,pct)
    else settle(out('share'),'—')
    const result=picked
      ?quote(PLANS.find(p=>p.value===picked),total,v.storage)
      :PLANS.map(p=>quote(p,total,v.storage)).filter(q=>!q.error).sort((a,b)=>a.cents-b.cents)[0]
    const d=out('detail')
    if(result&&!result.error){
      tween(out('bill'),result.cents,money)
      if(lastCents!==null&&lastCents!==result.cents&&!reduce.matches){const b=out('bill');b.classList.remove('is-glow');void b.offsetWidth;b.classList.add('is-glow')}
      lastCents=result.cents
      out('plan').textContent=result.plan.text
      d.textContent=result.detail;d.classList.remove('is-error')
    }else{
      settle(out('bill'),'—')
      out('plan').textContent=result?result.plan.text:''
      d.textContent=result?result.error:PLANS.length?'No listed plan fits this usage. Contact sales for a quote.':'Plan pricing unavailable. Reload to try again.'
      d.classList.add('is-error')
    }
    fit(result)
    const plan=result&&result.plan
    if(plan&&plan.included>0){
      const share=total/plan.included
      use.hidden=false
      out('use-label').textContent='Database operations used on '+plan.text+' ('+count(plan.included)+' included)'
      out('use').textContent=share<0.001&&total?'<0.1%':Math.round(share*1000)/10+'%'
      use.dataset.level=share>=1?(plan.value==='pro'?'warn':'over'):share>=.8?'warn':'ok'
      useBar.style.transform='scaleX('+Math.min(1,share)+')'
    }else use.hidden=true
  }
  addEventListener('pageshow',update)
  requestAnimationFrame(()=>movePill(picks[0],true))
  update()
})()
