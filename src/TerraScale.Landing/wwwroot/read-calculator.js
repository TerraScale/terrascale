(()=>{
  const root=document.getElementById('read-calculator')
  if(!root)return
  const section=document.getElementById('pricing')
  const reduce=matchMedia('(prefers-reduced-motion: reduce)')
  const dollars=new Intl.NumberFormat('en-US',{style:'currency',currency:'USD'})
  const grouped=new Intl.NumberFormat('en-US',{maximumFractionDigits:2})
  const money=cents=>dollars.format(cents/100)
  const count=n=>Math.round(n).toLocaleString('en-US')
  const ease=t=>t<.5?4*t*t*t:1-Math.pow(-2*t+2,3)/2
  const GIB=1073741824
  const PRO_CAP_MICROCENTS=100000*1000000
  const SHIFT={k:3,m:6,b:9,t:12}
  const UNITS=[[1e3,'thousand'],[1e6,'million'],[1e9,'billion'],[1e12,'trillion']]
  const fields=Array.from(root.querySelectorAll('.pl-num'))
  const ranges=Array.from(root.querySelectorAll('.pl-range'))
  const seg=root.querySelector('.pl-seg'),pill=seg.querySelector('i'),picks=Array.from(seg.querySelectorAll('button'))
  const num=v=>v===undefined||v===''?undefined:Number(v)
  const PLANS=picks.map(b=>({value:b.dataset.pick,text:b.textContent.trim(),base:num(b.dataset.base),bytes:num(b.dataset.bytes),included:num(b.dataset.included),rate:num(b.dataset.rate),storage:num(b.dataset.storage),extra:num(b.dataset.extra),max:num(b.dataset.max)}))
  const out=k=>root.querySelector('[data-result="'+k+'"]')
  const tiers=Array.from(section.querySelectorAll('.pl-tier'))
  const switcher=root.querySelector('.pl-switch')
  let manual=''
  let shown=null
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
    const {base,bytes,included,rate,storage:storageRate,extra:extraRate,max}=plan
    const enterprise=plan.value==='enterprise'
    const extra=enterprise?requests:Math.max(0,requests-Number(included))
    const gib=b=>grouped.format(Number(b)/GIB)+' GiB'
    const storageHundredths=Math.round(storage*100)
    const includedHundredths=Math.round(Number(bytes)/GIB*100)
    const extraHundredths=extraRate&&Number(bytes)>=0?Math.max(0,storageHundredths-includedHundredths):0
    const extendable=!!extraRate&&!!max
    if(Number(bytes)>=0&&storage*GIB>(extendable?Number(max):Number(bytes))){
      if(extendable){
        const before='Storage exceeds '+plan.text+'’s '+gib(max)+' total limit, including opt-in extra storage. ',after=' about Enterprise.'
        return {plan,short:'Over limit',kind:'warn',sales:[before,after],error:before+'Contact sales'+after}
      }
      if(enterprise){
        const before='Storage exceeds Enterprise’s '+gib(bytes)+' limit. ',after=' for a custom quote.'
        return {plan,short:'Over limit',kind:'warn',sales:[before,after],error:before+'Contact sales'+after}
      }
      return {plan,short:'Over limit',kind:'warn',error:'Storage exceeds this plan’s '+gib(bytes)+' limit. Reduce storage or choose a larger plan.'}
    }
    if(extra&&!enterprise&&plan.value!=='pro'){
      return {plan,short:'Over limit',kind:'warn',error:'This plan has a fixed monthly limit on database operations. Upgrade to Pro for extra operations.'}
    }
    if((enterprise&&!storageRate)||(extra&&!rate)){
      return {plan,short:'—',kind:'error',error:'Usage rates unavailable. Check plan pricing before estimating.'}
    }
    const requestMicrocents=extra*Number(rate||0)
    const storageMicrocents=enterprise?storageHundredths*Number(storageRate||0)*10000:extraHundredths*Number(extraRate||0)*10000
    if(!enterprise&&requestMicrocents>PRO_CAP_MICROCENTS){
      const before='This exceeds the $1,000 monthly Pro operation cap. Extra storage cannot raise it. ',after=' about Enterprise.'
      return {plan,short:'Over cap',kind:'warn',sales:[before,after],error:before+'Contact sales'+after}
    }
    const cents=Number(base)+Math.floor((requestMicrocents+storageMicrocents+500000)/1000000)
    const lines=[money(base)+' base']
    if(enterprise||extra)lines.push(money(requestMicrocents/1000000)+' for database operations')
    lines.push(enterprise?money(storageMicrocents/1000000)+' storage':extraHundredths?money(storageMicrocents/1000000)+' for '+grouped.format(extraHundredths/100)+' extra GiB':'storage included')
    const notes=[]
    if(extra&&!enterprise)notes.push('Requires an opt-in Pro operation cap of at least '+money(Math.floor((requestMicrocents+999999)/1000000))+' this UTC month.')
    if(extraHundredths)notes.push('Requires an opt-in extra storage limit of at least '+count(Math.ceil(extraHundredths/100))+' GiB.')
    return {plan,cents,detail:lines.join(' + ')+'.'+(notes.length?' '+notes.join(' '):'')}
  }
  const meta=new Map(fields.map(f=>[f,{min:Number(f.getAttribute('min')),max:Number(f.getAttribute('max')),dec:f.getAttribute('step')==='0.01',word:root.querySelector('[data-word="'+f.name+'"]')}]))
  const values=new Map()
  function parse(f){
    const {min,max,dec}=meta.get(f)
    const s=f.value.trim().toLowerCase().replace(/[,_\s]/g,'')
    if(!s)return {error:'Enter a number.'}
    const m=/^(\d+\.?\d*|\.\d+)([kmbt])?$/.exec(s)
    if(!m)return {error:dec?'Enter a number such as 12 or 1.5.':'Enter a number such as 25000 or 2.5m.'}
    const [integer,fraction='']=m[1].split('.')
    const shift=SHIFT[m[2]]||0
    const whole=Number(integer+fraction.padEnd(shift,'0').slice(0,shift))
    const tail=fraction.slice(shift)
    if(!dec&&/[1-9]/.test(tail))return {error:'Enter a whole number.'}
    const hundredths=Number(tail.slice(0,2).padEnd(2,'0'))+(tail[2]>='5'?1:0)
    const v=dec?(whole*100+hundredths)/100:whole
    if(v<min||v>max)return {error:'Enter a value from '+grouped.format(min)+' to '+grouped.format(max)+'.'}
    return {value:v}
  }
  function word(f,v){
    const {dec}=meta.get(f)
    if(v===undefined)return ''
    const format=(x,unit)=>{const r=Number(x.toFixed(x<10?2:x<100?1:0));return (r===x?'':'≈ ')+grouped.format(r)+' '+unit}
    if(dec)return v>=1024?format(v/1024,'TiB'):''
    for(let i=UNITS.length-1;i>=0;i--){
      const [n,unit]=UNITS[i]
      if(v<n)continue
      const x=v/n
      const r=Number(x.toFixed(x<10?2:x<100?1:0))
      if(r>=1000&&i<UNITS.length-1)return '≈ 1 '+UNITS[i+1][1]
      return (r===x?'':'≈ ')+grouped.format(r)+' '+unit
    }
    return ''
  }
  function check(f){
    const r=parse(f)
    f.setCustomValidity(r.error||'')
    values.set(f,r.value)
    meta.get(f).word.textContent=word(f,r.value)
    return r
  }
  function regroup(f){
    const raw=f.value
    if(!/^[\d,]*(\.\d*)?$/.test(raw))return
    const caret=f.selectionStart??raw.length
    const keep=raw.slice(0,caret).replace(/,/g,'').length
    const [int,frac]=raw.replace(/,/g,'').split('.')
    const next=int.replace(/^0+(?=\d)/,'').replace(/\B(?=(\d{3})+(?!\d))/g,',')+(frac!==undefined?'.'+frac:'')
    if(next===raw)return
    f.value=next
    let pos=0,seen=0
    while(pos<next.length&&seen<keep){if(next[pos]!==',')seen++;pos++}
    if(document.activeElement===f)f.setSelectionRange(pos,pos)
  }
  function tidy(f){
    const v=values.get(f)
    if(v!==undefined&&f.validity.valid)f.value=grouped.format(v)
  }
  const spans=new Map(ranges.map(r=>{const f=document.getElementById(r.dataset.for);return [r,{f,...meta.get(f)}]}))
  function toPos(r,v){
    const {min,max,dec}=spans.get(r)
    if(v<=min)return 0
    if(min===0){
      const base=dec?.01:1
      if(v<=base)return 1
      const lo=Math.log10(base),hi=Math.log10(max)
      return 1+Math.round(Math.min(1,Math.max(0,(Math.log10(v)-lo)/(hi-lo)))*999)
    }
    const lo=Math.log10(min),hi=Math.log10(max)
    return Math.round(Math.min(1,Math.max(0,(Math.log10(v)-lo)/(hi-lo)))*1000)
  }
  function fromPos(r,pos){
    const {min,max,dec}=spans.get(r)
    if(pos<=0)return min
    if(pos>=1000)return max
    const base=min===0?(dec?.01:1):min
    const frac=min===0?(pos-1)/999:pos/1000
    const lo=Math.log10(base),hi=Math.log10(max)
    const raw=Math.pow(10,lo+(hi-lo)*frac)
    const mag=Math.pow(10,Math.max(0,Math.floor(Math.log10(Math.max(raw,1)))-1))
    const v=dec&&raw<10?Math.round(raw*100)/100:Math.round(raw/mag)*mag
    return Math.min(max,Math.max(base,v))
  }
  function syncRange(r,v){
    const {dec}=spans.get(r)
    r.value=toPos(r,v)
    r.setAttribute('aria-valuetext',grouped.format(v)+(dec?' GiB':''))
    r.style.setProperty('--p',Number(r.value)/10+'%')
  }
  function emulate(){
    interacted=true
    manual=''
    update()
  }
  ranges.forEach(r=>{
    const {f,dec}=spans.get(r)
    check(f);tidy(f)
    syncRange(r,values.get(f)||0)
    r.addEventListener('input',()=>{
      const v=fromPos(r,Number(r.value))
      f.value=grouped.format(v)
      check(f)
      r.setAttribute('aria-valuetext',grouped.format(v)+(dec?' GiB':''))
      r.style.setProperty('--p',Number(r.value)/10+'%')
      emulate()
    })
    f.addEventListener('input',()=>{regroup(f);const v=check(f).value;if(v!==undefined)syncRange(r,v);emulate()})
    f.addEventListener('blur',()=>tidy(f))
    f.addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();tidy(f)}})
  })
  function movePill(btn,instant){
    pill.style.opacity=btn?1:0
    if(!btn||getComputedStyle(pill).display==='none')return
    const box=seg.getBoundingClientRect(),b=btn.getBoundingClientRect()
    const prev=pill.style.transition
    if(instant)pill.style.transition='none'
    pill.style.width=b.width+'px'
    pill.style.transform='translateX('+(b.left-box.left)+'px)'
    if(instant){pill.offsetWidth;pill.style.transition=prev}
  }
  function select(value,reposition){
    const btn=picks.find(b=>b.dataset.pick===value)
    picks.forEach(b=>{const on=b===btn;b.setAttribute('aria-checked',on);b.tabIndex=on||(!btn&&b===picks[0])?0:-1})
    if(value!==shown||reposition)movePill(btn,shown===null)
    shown=value
  }
  picks.forEach((btn,i)=>{
    btn.addEventListener('click',()=>{
      interacted=true
      manual=btn.dataset.pick
      update()
    })
    btn.addEventListener('keydown',e=>{
      const n=picks.length,to={ArrowRight:(i+1)%n,ArrowDown:(i+1)%n,ArrowLeft:(i+n-1)%n,ArrowUp:(i+n-1)%n,Home:0,End:n-1}[e.key]
      if(to===undefined)return
      e.preventDefault();picks[to].focus();picks[to].click()
    })
  })
  switcher.addEventListener('click',()=>{
    manual=''
    update()
    const on=picks.find(b=>b.getAttribute('aria-checked')==='true')
    if(on)on.focus()
  })
  addEventListener('resize',()=>movePill(picks.find(b=>b.getAttribute('aria-checked')==='true'),true))
  const tips=Array.from(root.querySelectorAll('.pl-help'))
  function closeTips(except){
    tips.forEach(h=>{if(h!==except){h.classList.remove('is-open');h.querySelector('.pl-tip').setAttribute('aria-expanded','false')}})
  }
  tips.forEach(h=>{
    const b=h.querySelector('.pl-tip')
    b.addEventListener('click',e=>{
      e.stopPropagation()
      const open=!h.classList.contains('is-open')
      closeTips(h)
      h.classList.toggle('is-open',open)
      b.setAttribute('aria-expanded',open)
    })
  })
  document.addEventListener('click',e=>{if(!e.target.closest('.pl-help'))closeTips()})
  root.addEventListener('keydown',e=>{if(e.key==='Escape'){closeTips();root.classList.add('tips-off')}})
  root.addEventListener('pointermove',()=>root.classList.remove('tips-off'))
  root.addEventListener('focusin',e=>{if(e.target.classList.contains('pl-tip'))root.classList.remove('tips-off')})
  const gaugeEl=root.querySelector('.pl-gauge'),gMiss=gaugeEl.querySelector('.pl-g-miss'),gHits=gaugeEl.querySelector('.pl-g-hits'),gTip=gaugeEl.querySelector('.pl-g-tip')
  const pct=v=>v<=0?'0%':v<.1?'<0.1%':v>=100?'100%':Math.min(99.9,Math.floor(v*10+1e-9)/10)+'%'
  let gNow=null,gRaf=0,lastCents=null
  function drawGauge(m){
    const gap=m>0&&m<100?Math.min(2.6,m,100-m):0
    const hitLen=Math.max(0,100-m-gap)
    gMiss.style.strokeDasharray=m+' 200'
    gMiss.style.opacity=m>0?'':'0'
    gHits.style.strokeDasharray=hitLen+' 200'
    gHits.style.strokeDashoffset=-(m+gap)
    gHits.style.opacity=hitLen>0?'':'0'
    const a=Math.PI*(1-m/100)
    gTip.setAttribute('cx',(110+92*Math.cos(a)).toFixed(2))
    gTip.setAttribute('cy',(110-92*Math.sin(a)).toFixed(2))
  }
  function gauge(m,empty){
    gaugeEl.classList.toggle('is-empty',empty)
    cancelAnimationFrame(gRaf)
    const from=gNow,t0=performance.now(),dur=720
    if(empty||reduce.matches||from===null||from===m){gNow=m;drawGauge(m);return}
    const step=now=>{
      const u=Math.min(1,(now-t0)/dur)
      gNow=from+(m-from)*ease(u)
      drawGauge(gNow)
      if(u<1)gRaf=requestAnimationFrame(step)
    }
    gRaf=requestAnimationFrame(step)
  }
  const use=root.querySelector('.pl-use'),useBar=use.querySelector('b')
  function fit(result,best){
    tiers.forEach(t=>{
      const on=interacted&&!!result&&!result.error&&t.dataset.plan===result.plan.value
      const was=t.classList.contains('is-fit')
      t.classList.toggle('is-fit',on)
      if(on&&!was&&!reduce.matches){t.classList.remove('sheen');void t.offsetWidth;t.classList.add('sheen')}
      const label=t.querySelector('.pl-fit')
      label.textContent=on?(result===best?'Best plan for your estimate: ':'Your estimate: ')+money(result.cents):''
    })
  }
  tiers.forEach(t=>t.addEventListener('animationend',e=>{if(e.animationName==='sheen')t.classList.remove('sheen')}))
  function salesDetail(el,before,after){
    el.textContent=''
    el.append(before)
    const link=document.createElement('a')
    link.className='pl-sales-link'
    link.href='mailto:support@terrascale.tech'
    link.textContent='Contact sales'
    el.append(link,after)
  }
  function bill(result,best){
    const b=out('bill'),d=out('detail'),badge=out('mode')
    b.classList.remove('is-none','is-info')
    d.classList.remove('is-error','is-warn','is-info')
    if(result&&!result.error){
      tween(b,result.cents,money)
      if(lastCents!==null&&lastCents!==result.cents&&!reduce.matches){b.classList.remove('is-glow');void b.offsetWidth;b.classList.add('is-glow')}
      lastCents=result.cents
      out('plan').textContent=result.plan.text
      d.textContent=result.detail
    }else if(!result&&PLANS.length){
      b.classList.add('is-none','is-info')
      settle(b,'Custom quote')
      lastCents=null
      out('plan').textContent=''
      salesDetail(d,'No listed plan fits this usage. ',' for a custom quote.')
      d.classList.add('is-info')
    }else if(result){
      b.classList.add('is-none')
      settle(b,result.short)
      lastCents=null
      out('plan').textContent=result.plan.text
      if(result.sales)salesDetail(d,result.sales[0],result.sales[1])
      else d.textContent=result.error
      d.classList.add(result.kind==='error'?'is-error':'is-warn')
    }else{
      b.classList.add('is-none')
      settle(b,'—')
      lastCents=null
      out('plan').textContent=''
      d.textContent='Plan pricing unavailable. Reload to try again.'
      d.classList.add('is-error')
    }
    badge.hidden=!result||result!==best
    const offerBest=!!best&&!!result&&result!==best
    const offerCustom=!best&&!!result&&PLANS.length>0
    switcher.hidden=!offerBest&&!offerCustom
    if(offerBest)switcher.textContent='Switch to '+best.plan.text+' · '+money(best.cents)+' a month'
    else if(offerCustom)switcher.textContent='Back to custom quote'
  }
  function update(){
    const invalid=fields.find(input=>!input.validity.valid)
    if(invalid){
      for(const k of ['misses','hits','total','share'])settle(out(k),'—')
      const b=out('bill');b.classList.remove('is-info');b.classList.add('is-none');settle(b,'—')
      out('plan').textContent='';out('mode').hidden=true;switcher.hidden=true
      const label=invalid.labels&&invalid.labels[0]?invalid.labels[0].textContent.trim()+': ':''
      const d=out('detail');d.textContent=label+invalid.validationMessage;d.classList.remove('is-warn','is-info');d.classList.add('is-error')
      let bestMoved=false
      picks.forEach(btn=>{if(btn.classList.contains('is-best')){btn.classList.remove('is-best');bestMoved=true}})
      select(manual,bestMoved)
      gauge(0,true);lastCents=null;use.hidden=true;fit(null,null)
      return
    }
    const v=Object.fromEntries(fields.map(input=>[input.name,values.get(input)]))
    const misses=Math.min(v.reads,v.queries*v.locations*v.fills)
    const total=misses+v.other
    tween(out('misses'),misses,count)
    tween(out('hits'),v.reads-misses,count)
    tween(out('total'),total,count)
    gauge(v.reads>0?Math.max(misses/v.reads*100,misses?.8:0):0,v.reads<=0)
    if(v.reads>0)tween(out('share'),(v.reads-misses)/v.reads*100,pct)
    else settle(out('share'),'—')
    const quotes=PLANS.map(p=>quote(p,total,v.storage))
    const best=quotes.filter(q=>!q.error).sort((a,b)=>a.cents-b.cents)[0]
    if(manual&&best&&best.plan.value===manual)manual=''
    const result=manual?quotes.find(q=>q.plan.value===manual):best
    let bestMoved=false
    picks.forEach(b=>{
      const on=!!best&&b.dataset.pick===best.plan.value
      if(b.classList.contains('is-best')!==on){b.classList.toggle('is-best',on);bestMoved=true}
    })
    select(result?result.plan.value:'',bestMoved)
    bill(result,best)
    fit(result,best)
    const plan=result&&result.plan
    if(plan&&plan.included>0){
      const share=total/plan.included
      const tenths=Math.round(share*1000)
      use.hidden=false
      out('use-label').textContent='Database operations used on '+plan.text+' ('+count(plan.included)+' included)'
      out('use').textContent=!total
        ?'0%'
        :share<.001
          ?'<0.1%'
          :total<plan.included
            ?Math.min(99.9,tenths/10)+'%'
            :total>plan.included&&tenths<=1000
              ?'>100%'
              :grouped.format(tenths/10)+'%'
      use.dataset.level=result.error&&total>plan.included?'over':share>=.8?'warn':'ok'
      useBar.style.transform='scaleX('+Math.min(1,share)+')'
    }else use.hidden=true
  }
  addEventListener('pageshow',()=>{ranges.forEach(r=>{const {f}=spans.get(r);const v=check(f).value;tidy(f);if(v!==undefined)syncRange(r,v)});update()})
  requestAnimationFrame(()=>movePill(picks.find(b=>b.getAttribute('aria-checked')==='true'),true))
  update()
})()
