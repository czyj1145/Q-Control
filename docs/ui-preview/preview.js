const $=q=>document.querySelector(q)
const icon=k=>`<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linecap="round" stroke-linejoin="round"><path d="${paths[k]}"/></svg>`
const esc=t=>String(t).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('"','&quot;')
const scheme=matchMedia('(prefers-color-scheme:light)')
const themeKey='qcontrol-preview-theme'
function preferredTheme(){
 try{
  const n=Number(localStorage.getItem(themeKey))
  return [0,1,2].includes(n)?n:0
 }catch{return 0}
}
function applyTheme(){
 const light=s.theme===1||(s.theme===2&&scheme.matches)
 document.documentElement.classList.toggle('light',light)
 document.documentElement.dataset.theme=light?'light':'dark'
}
function themePicker(){
 const light=document.documentElement.classList.contains('light')
 return '<div class="appearance" role="group" aria-label="昼夜模式">'+['日间','夜间'].map((t,i)=>
  `<button aria-pressed="${light===(i===0)}" onclick="set('theme',${1-i})">${icon(i?'Moon':'Sun')}${t}</button>`).join('')+'</div>'
}
scheme.addEventListener('change',()=>{if(s.theme===2)render()})
const codes='OVERVIEW PERFORMANCE COOLING LIGHTING SYSTEM HARDWARE DIAGNOSTICS SETTINGS'.split(' ')
const pages='总览 性能 散热 背光 系统 硬件 诊断中心 设置'.split(' ')
const symbols='Dash Perf Fan Sun Sys Hardware User Gear'.split(' ')
const modes=['办公','游戏','狂暴'], channels=['CPU','GPU','SYS']
const s={theme:preferredTheme(),mode:1,plan:2,screen:68,ec:true,cam:true,follow:true,period:60,light:true,custom:false,
  count:0,floor:30,wall:92,gap:3,delay:5,guard:true,log:true,level:90,
  CPU:45,GPU:40,SYS:40,n0:'配置一',n1:'配置二',n2:'配置三',update:0,source:0}
let page=0,timer,downloadTimer
const get=(k,v=0)=>s[k]??=v
const act=(t,fn,c='')=>`<button class="${c}" onclick="${fn}">${t}</button>`
const group=(...items)=>'<div class="wrap">'+items.join('')+'</div>'
const stack=(...items)=>'<div class="stack">'+items.join('')+'</div>'
const grid=(a,b,c='')=>`<div class="grid ${c}">${a+b}</div>`
const card=(k,t,...items)=>`<section data-icon="${k}"><h2>${icon(k)}${t}</h2>${items.join('')}</section>`
const ecDisabled=()=>s.untrusted?'ec-disabled':''
const ecCard=(iconName,title,...items)=>{
 const markup=card(iconName,title,...items)
 if(!s.untrusted)return markup
 return markup.replace('<section ','<section class="ec-disabled" inert ').replace('</h2>','</h2><p>机型未适配 · EC 通信禁用</p>')
}
const row=(t,v)=>`<div class="row"><span>${t}</span><span>${v}</span></div>`
const note=t=>'<p>'+t+'</p>'
const kv=obj=>Object.entries(obj).map(([k,v])=>row(k,v)).join('')
const field=(ok,t)=>'<fieldset '+(ok?'':'disabled')+'>'+t+'</fieldset>'
const tabs=(k,a)=>group(...a.map((t,i)=>act(t,`set('${k}',${i})`,get(k)===i?'on':'')))
const toggle=(k,v=false)=>`<button role="switch" aria-checked="${!!get(k,v)}" class="switch ${s[k]?'on':''}" onclick="set('${k}',${!s[k]})"></button>`
const sw=(t,k,v)=>row(t,toggle(k,v))
const select=(k,a)=>`<select onchange="set('${k}',selectedIndex)">${a.map((t,i)=>`<option ${get(k)===i?'selected':''}>${esc(t)}</option>`).join('')}</select>`
const textBox=(k,v='',n=80)=>`<input type="text" maxlength="${n}" value="${esc(get(k,v))}" onchange="s['${k}']=value">`
const range=(k,v,min=0,max=100,u='%',step=1)=>`<input type="range" aria-label="${k}" min="${min}" max="${max}" step="${step}" value="${get(k,v)}" oninput="fillRange(this);s['${k}']=+value;nextElementSibling.value=value+' ${u}'" onchange="render()"><output>${s[k]} ${u}</output>`
const values=(prefix,items)=>items.map(([k,t,v,u,min,max,step])=>row(t,range(prefix+k,v,min,max,u,step))).join('')
const mark=t=>'<span class="accent">'+t+'</span>'
const done=t=>act(t,`toast('${t}')`)
const confirmBtn=(t,fn,info='此操作仅改变本页的示例状态。')=>act(t,`ask('${t}','${info}',()=>{${fn}})`,'warn')
function toast(t){clearTimeout(timer);$('#notice').textContent='预览 · '+t;timer=setTimeout(()=>$('#notice').textContent='',2400)}
function modal(t,html){$('#body').innerHTML='<h2>'+t+'</h2>'+html;$('dialog').showModal()}
function ask(t,desc,fn){
 modal(t,note(desc)+note('离线演示，不调用设备或系统服务。')+'<br><button id="yes" class="primary">确认模拟</button>')
 $('#yes').onclick=()=>{$('dialog').close();fn();render();toast(t)}
}
function go(p){
 page=p
 render()
 scrollTo(0,0)
}
function set(k,v){
 if(k==='theme'){try{localStorage.setItem(themeKey,String(v))}catch{/* File previews can disable storage. */}}
 if(k==='ec'&&v)return ask('允许 EC 模拟写入','仍需完成机型校验和高风险命令授权。',()=>s.ec=true)
 if(k==='gfx'&&s.mux===false)return
 if(k==='mode'||k==='gfx'||k==='max'){
  if(!s.ec||s.vendor||s.untrusted)return toast('EC 写入受限，请检查设置和机型信任状态')
  return ask(k==='mode'?'切换到'+modes[v]+'模式':k==='gfx'?'切换显卡输出':'更改最大转速',
   '需要管理员权限、机型校验、EC 总闸及二次授权。'+(k==='gfx'?'重启后生效。':''),()=>{
    s[k]=v
    if(k==='mode'){delete s.lightSlot;if(s.follow)s.plan=[1,2,3][v];if(!s.fixed){s.slot=v;s.changed=true}}
    if(k==='gfx')s.reboot=true
   })
 }
 s[k]=v
 if(k==='custom'&&!v)s.manual=false
 if(k==='floor')channels.forEach(t=>s[t]=Math.max(v,s[t]))
 if(k==='override')delete s.lightSlot
 if(k==='fixed'&&(!v||s.slot===undefined))s.slot=s.mode
 if(k==='board'&&v)s.zone=3
 if(k==='ec'&&!v||k==='vendor'&&v||k==='untrusted'&&v)s.custom=s.manual=s.max=false
 if(k==='log'&&!v&&s.record)capture()
 if(k==='floor')for(const a of [...Object.values(curves),...Object.values(savedCurves).map(pair=>pair[1])])a.forEach((x,i)=>a[i]=Math.max(x,v))

 render()
}
const modeButtons=()=>field(!s.untrusted,tabs('mode',modes.map((t,i)=>icon(['ModeOffice','ModeGame','ModeBeast'][i])+t)))
const writable=()=>s.ec&&!s.vendor&&!s.untrusted
const blocked=()=>writable()?'':note('EC 受限 · '+(s.vendor?'原厂进程占用，EC 通信已暂停':s.untrusted?'未适配机型，禁止常规 EC 通信':'写入总闸已关闭'))
const power=()=>row('屏幕亮度',range('screen',68))
const fanState=()=>!writable()?'已停写':s.max?'最大转速':!s.custom?'固件控制':s.manual?'手动控制':'自动曲线'
const gpuHotspot='64 °C'
function meter(j){
 const temp=[64,52][j]
 return `<div class="dial"><svg viewBox="-7 -7 134 134"><circle cx="60" cy="60" r="63" fill="none" stroke="currentColor" stroke-width="3" stroke-dasharray="1.5 5.1" opacity=".85"/>
  <circle cx="60" cy="60" r="53" fill="none" stroke="var(--well)" stroke-width="8"/>
  <circle cx="60" cy="60" r="53" fill="none" stroke="currentColor" stroke-width="8" pathLength="100" stroke-dasharray="${temp} 100" stroke-linecap="butt" transform="rotate(-90 60 60)"/></svg>
  <div class="reading"><span>${temp}<sup>°</sup></span><small>${j?'热点 '+gpuHotspot:'温度'}</small></div></div>`
}
const metrics=['CPU 温度','GPU 温度','CPU 风扇','GPU 风扇','CPU 功耗','GPU 功耗']
const units=['°C','°C',' RPM',' RPM',' W',' W']
const colors=['var(--acc)','var(--acc2)','var(--ok)']
function samples(){
 return Array.from({length:s.period+1},(_,i)=>metrics.map((_,j)=>{
 const x=i-s.period
 return Math.round([64,52,2860,2410,36,28][j]+[8,6,350,300,15,11][j]*(Math.sin(x*.24+j)+.4*Math.cos(x*.7+j)+.22*Math.sin(x*2.1))*Math.min(1,-x/4))
 }))
}
const historyColumns=()=>s.untrusted?[0,1,4,5]:[0,1,2,3,4,5]
function csv(){
 const columns=historyColumns()
 const a=document.createElement('a')
 a.href=URL.createObjectURL(new Blob(['\ufeff相对秒,'+columns.map(i=>metrics[i]).join(',')+'\n'+samples().map((v,i)=>[i-s.period,...columns.map(j=>v[j])].join(',')).join('\n')],{type:'text/csv'}))
 a.download='Q-Control-preview.csv';a.click();setTimeout(()=>URL.revokeObjectURL(a.href),5000)
}
let heldSecond=null
function inspectHistory(e,pin=false){
 const r=e.currentTarget.getBoundingClientRect()
 const n=Math.max(0,Math.min(s.period,Math.round((e.clientX-r.left)*s.period/r.width)))
 if(pin)heldSecond=heldSecond===n?null:n
 showSample(heldSecond??n)
}
function showSample(index){
 const rows=$('.middle')
 if(!rows)return
 const n=index??s.period
 const data=samples()[n]
 rows.querySelectorAll('.signal b').forEach((el,i)=>el.textContent=data[historyColumns()[i]])
 rows.querySelectorAll('.cursor').forEach(el=>{
  el.style.visibility=index==null?'hidden':'visible'
  el.setAttribute('x1',600*n/s.period)
  el.setAttribute('x2',600*n/s.period)
 })
 $('#instant').textContent=index==null?'当前':(n-s.period)+'s'
 $('#sampleHint').textContent=heldSecond==null?'点击波形锁定':'已锁定　×'
}
function releaseSample(){heldSecond=null;showSample(null)}
function historyPanel(){
 const traceColor=j=>j%2?'var(--violet)':'var(--cyan)'
 const data=samples()
 heldSecond=null
 const pairs=[['温度','°C',100],['转速','RPM',5000],['功耗','W',80]]
 const traces=pairs.map(([name,unit,limit],i)=>{
  if(s.untrusted&&i===1)return '<div class="scope ec-disabled"><div class="metric-label" data-metric="1">转速<small>RPM</small></div><p>机型未适配 · EC 通信禁用</p></div>'
  const ids=[i*2,i*2+1]
  const plot=ids.map(j=>{
   if(!get('series'+j,true))return ''
   const points=data.map((a,n)=>[600*n/s.period,78-76*a[j]/limit].join(',')).join(' ')
   return `<defs><linearGradient id="g${j}" x2="0" y2="1"><stop stop-color="${traceColor(j)}" stop-opacity=".13"/><stop offset="1" stop-color="${traceColor(j)}" stop-opacity=".01"/></linearGradient></defs>
    <polygon points="0,80 ${points} 600,80" fill="url(#g${j})"/>
    <polyline points="${points}" stroke="${traceColor(j)}" stroke-width="1.8" vector-effect="non-scaling-stroke" fill="none"/>`
  }).join('')
  const rows=ids.map(j=>{
   const v=data.map(a=>a[j])
   return act(`<i style="color:${traceColor(j)}"></i>${channels[j%2]}<b>${v.at(-1)}</b><span>${Math.min(...v)}</span><span>${Math.round(v.reduce((a,b)=>a+b)/v.length)}</span><span>${Math.max(...v)}</span>`,
    `set('series${j}',${!s['series'+j]})`,s['series'+j]?'signal':'signal off')
  }).join('')
  return `<div class="scope"><div class="metric-label" data-metric="${i}">${name}<small>${unit}</small></div>
   <svg onpointermove="inspectHistory(event)" onpointerleave="showSample(heldSecond)" onclick="inspectHistory(event,true)" viewBox="0 0 600 80" preserveAspectRatio="none">${plot}<line class="cursor" y1="0" y2="80"/></svg>
   <div>${rows}</div></div>`
 }).join('')
 return card('Chart','历史趋势 <button id="sampleHint" class="ghost" onclick="releaseSample()">点击波形锁定</button>',
  `<div class="bar timeline"><div class="presets">${[60,150,300].map(n=>act(n+'s','set(&quot;period&quot;,'+n+')',s.period===n?'on':' ')).join('')}</div><span>${range('period',60,30,1200,'秒',30)}</span>${act('导出 CSV','csv()')}</div>
  <div class="scale"><small>−${s.period} s</small><small>−${s.period/2} s</small><small>现在</small><span><b id="instant">当前</b><b>最低</b><b>均值</b><b>峰值</b></span></div>${traces}`)
}
const segments=n=>`<div class="segments"><div style="width:${n}%"></div></div>`
function processor(j){
 const info=j?[['占用',24,'%'],['功耗',28,'W'],['频率','1.86','GHz'],['显存',3.1,'GB']]:
  [['占用',38,'%'],['功耗',36,'W'],['频率','3.72','GHz'],['电压','1.12','V']]
 return `<section class="chip ${j?'violet':''}">
 <h2>${icon(j?'Gpu':'Cpu')}${channels[j]}<small>${j?'RTX 4060 Laptop':'Core i7-13620H'}</small></h2>
 <div class="chipbody">${meter(j)}<div class="stats">${info.map(([k,v,u])=>`<div>${k}<b>${v}</b><small>${u}</small></div>`).join('')}</div></div>
 ${segments(info[0][1])}</section>`
}
function boost(){
 return `<section class="hub"><small>PROFILE　/　0${s.mode+1}</small><b>${modes[s.mode]}模式</b>
 ${modeButtons()}<span class="readout">电源计划 · ${['平衡','节能','高性能','卓越性能'][s.plan]}</span></section>`
}
function coolingSummary(){
 return ecCard('Fan','散热系统'+'<small>'+fanState()+'</small>',
 `<div class="fan-summary ${s.count?'compact':''}">`+fans().map((t,i)=>`<div class="rpm"><span>${t}</span><b>${fanSpeed[i]}</b><small>RPM</small>${segments(fanDuty(i))}<small title="占空比">${fanDuty(i)}%</small></div>`).join('')+'</div>',
 row('PCH 温度','56 °C'))
}
function storageSummary(){
 const devices=storageDevices.slice(0,get('diskCount',1))
 const used=devices.reduce((total,disk)=>total+disk.used,0)
 const capacity=devices.reduce((total,disk)=>total+disk.used+disk.available,0)
 return card('Ram','资源占用',
 ...[['物理内存','13.6 / 32',43],['虚拟内存','19.3 / 48',40],['总存储占用',used+' / '+capacity,used/capacity*100]].map(([k,v,n])=>
 `<div class="resource">${k}${segments(n)}<b>${v} GB</b></div>`))
}
// A continuous line field behind both processors changes amplitude with the profile.
function ribbon(){
 const lines=Array.from({length:32},(_,i)=>{
  const phase=i/31
  const points=Array.from({length:121},(_,x)=>{
   const y=160+phase*58+(28+s.mode*9)*Math.sin(x*.108+phase*2.6)+15*Math.cos(x*.195-phase*3)
   return (x*10)+','+y.toFixed(1)
  })
  return `<polyline points="${points.join(' ')}" opacity="${.18+.44*phase}"/>`
 }).join('')
 return `<svg class="ribbon" aria-hidden="true" viewBox="0 0 1200 220" preserveAspectRatio="none">
 <defs><linearGradient id="flow"><stop stop-color="var(--ribbon-start,#81c4dd)"/><stop offset=".5" stop-color="var(--ribbon-mid,#c3c7b1)"/><stop offset="1" stop-color="var(--ribbon-end,#b9a8e2)"/></linearGradient></defs>
 <g fill="none" stroke="url(#flow)" stroke-width="1.1">${lines}</g></svg>`
}
const shortcut=(k,label,value,fn,on=false)=>{
 const disabled=s.untrusted&&(k==='Fan'||k==='Keyboard')
 const button=act(icon(k)+'<strong>'+label+'</strong><small>'+esc(disabled?'机型未适配':value)+'</small>',fn,'shortcut'+(disabled?' ec-disabled':on?' active':''))
 return disabled?button.replace('<button ','<button disabled '):button
}
function toggleBacklight(){
 if(!writable())return toast('当前机型限制写入')
 const p=currentLight()
 if(s.board)set(p+'level',get(p+'level',2)?0:2)
 else set(p+'on',!get(p+'on',true))
}
function shortcuts(){
 return card('Sliders','快捷控制',
  '<div class="shortcuts">'+[
   shortcut('Fan','最大转速',s.max?'已开启':'未开启',`set('max',${!s.max})`,s.max),
   s.backlight===false?'':shortcut('Keyboard','键盘背光',lightName(),'toggleBacklight()',lightName()!=='关闭'),
   shortcut('Window','Win 键',s.lock?'已锁定':'未锁定',`set('lock',${!s.lock})`,s.lock),
   shortcut('FnLock','Fn Lock',s.fnLock?'已锁定':'未锁定',`set('fnLock',${!s.fnLock})`,s.fnLock),
   shortcut('Touchpad','触控板',get('touchpad',true)?'已启用':'已关闭',`set('touchpad',${!s.touchpad})`,s.touchpad),
   shortcut('Monitor','摄像头',s.cam?'已启用':'已关闭',`set('cam',${!s.cam})`,s.cam)
  ].join('')+'</div>',power(),row('系统音量',range('volume',55)))
}
function dash(){
 return `<div class="console">
 <div class="banks crest">${ribbon()}${processor(0)+boost()+processor(1)}</div>
 <div class="middle">${historyPanel()+shortcuts()}</div>
 <div class="banks lower">${coolingSummary()+storageSummary()+card('Battery','网络与供电',
 `<div class="charge"><div class="battery"><div></div></div><b>86<small>%</small></b><span>交流供电</span></div>`,
 row('下行 / 上行','↓ 4.8 MB/s　↑ 362 KB/s'),row('接收 / 发送','6.28 GB　/　1.12 GB'),
 row('充电 / 健康度','+12.4 W　/　93.8%'))}</div>
 <div class="bar event"><span>${icon('Log')}${events.at(-1)}</span><span>已运行　03:24:10</span></div></div>`
}
const track=n=>`<div class="track"><div style="width:${n}%"></div></div>`
const gfx=['混合输出','独显直连','仅核显']
function choices(k,icons,options,captions){
 return '<div class="choices">'+options.map((t,i)=>act(icon(icons[i])+'<b>'+t+'</b><small>'+captions[i]+'</small>',`set('${k}',${i})`,get(k)===i?'on':'')).join('')+'</div>'
}
function perf(){
 const operating=ecCard('Perf','系统性能模式'+badge(modes[s.mode]+'模式'),
  blocked(),choices('mode',['ModeOffice','ModeGame','ModeBeast'],modes,['安静办公','性能与噪声均衡','优先性能']),
  '<div class="mode-controls">'+sw('拔电自动切办公模式','battery',true)+power()+'</div>')
 const graphics=s.mux===false?ecCard('Gpu','显卡输出',note('此示例机型不支持切换显卡输出。')):ecCard('Gpu','显卡输出',blocked(),
  choices('gfx',['GfxHybrid','GfxDgpu','GfxIgpu'],gfx,['自动切换 · 日常省电','独显直接驱动屏幕 · 需重启','关闭独显 · 需重启']),
  s.reboot?reboot():note('切换输出需要重启。仅核显时独显调校不可用。'))
 const plans=card('Power','Windows 电源计划<small>跟随性能模式</small>'+toggle('follow'),
  group(tabs('plan',['平衡','节能','高性能','卓越性能'])))
 return stack(grid(operating,area('graphics',graphics),'perf-top'),grid(cpu(),stack(gpu(),plans),'perf-tuning'))
}
const intel=[['pl1','PL1 持续功耗',45,'W',10,150],['pl2','PL2 短时功耗',90,'W',10,220]]
const amd=[['spl','SPL 持续功耗',45,'W',10,120],['sppt','SPPT 慢速功耗',65,'W',10,160],['fppt','FPPT 快速功耗',90,'W',10,200]]
const volts=['Core 核心','Cache 缓存','E-Cache 能效核缓存','GT 核显','GT Unslice','SA 系统代理'].map((v,i)=>['v'+i,v,0,'mV',-150,0])
function resetKeys(prefix,items){items.forEach(([k,,v])=>s[prefix+k]=v);render()}
function cpu(){
 const n=get('config'),p='cpu'+get('platform')+n,limits=s.platform?amd:intel
 const library=group(tabs('platform',['Intel','AMD']),tabs('config',[s.n0,s.n1,s.n2].map(esc)))
 const actions=group(act('启用配置',`set('active',${n})`),act('保存',`saveCPU('${p}')`),
  act('应用',`saveCPU('${p}',true)`,'primary'),
  confirmBtn('恢复固件默认',`resetKeys('${p}',${s.platform?'amd':'intel.concat(volts)'})`))
 return (s.platform?ecCard:card)('Cpu','CPU 功耗与欠压　<small>生效 · '+esc(s['n'+get('active')])+'</small>'+toggle('tuning',true),
  library,row('配置名称',textBox('n'+n,'',16)+act('重命名',`renameCPU(${n})`)),
  '<div class="volts limits">'+values(p,limits)+'</div>',
  s.platform?kv({'控制方式':'EC 功耗覆盖','当前 SPL / SPPT / FPPT':'45 / 65 / 90 W'}):
   sw('BIOS 欠压锁定','bios')+field(!s.bios,'<div class="volts">'+values(p,volts)+'</div>'),
  row('调校通道',select('conflict',['可用','ThrottleStop 占用','XTU 占用','驱动不可用'])+(s.conflict?act('重新检测',`set('conflict',0)`):'')),
  field(!s.conflict&&s.tuning,actions),note(s.platform?'解除覆盖后交回 EC。':'需管理员权限和 PawnIO，PL2 应不低于 PL1。'),'<p class="warn"><b>调校免责声明</b>　CPU 功耗调整与降压可能引起死机、重启或数据丢失。请小幅调整并逐步验证稳定性，出现异常及时复位。</p>')
}
function renameCPU(n){
 const k='n'+n
 s[k]=s[k].trim().slice(0,16)||'配置'+(n+1)
 render();toast('配置名已保存')
}
function saveCPU(p,apply){
 if(!s.platform&&s[p+'pl2']<s[p+'pl1'])return toast('PL2 低于 PL1')
 s['saved'+p]=Object.fromEntries(Object.entries(s).filter(([k])=>k.startsWith(p)))
 if(apply)s.active=s.config
 render();toast(apply?'调校已应用':'配置已保存')
}
function offsetControl(key,title,min,max){
 return row(title,range(key,0,min,max,'MHz')+
  '<div class="stepper">'+act('−',`set('${key}',Math.max(${min},s.${key}-5))`)+
  act('+',`set('${key}',Math.min(${max},s.${key}+5))`)+'</div>')
}
function gpu(){
 const stats={'核心温度':'52 °C','热点温度':gpuHotspot,'实时功耗':'28 W','核心频率':'1,860 MHz',
  '显存频率':'8,000 MHz','电源状态':'P2','PCIe 链路':'PCIe 4.0 ×8 · 示例'}
 const snapshot='<div class="tiles gpu-snapshot">'+Object.entries(stats).map(([label,value])=>
  `<div><small>${label}</small><b>${value}</b></div>`).join('')+'</div>'
 return card('Oc','显卡超频与实时状态'+badge('RTX 4060'),
  s.gfx===2?note('仅核显模式下独显不可用。'):snapshot,
  field(s.gfx!==2,
   offsetControl('occore','核心偏移',-200,250)+offsetControl('ocmem','显存偏移',-500,1000)+
   row('生效偏移',get('offset','0 / 0 MHz'))+
   group(act('应用',`set('offset',s.occore+' / '+s.ocmem+' MHz')`,'primary'),
    act('复位',`s.occore=s.ocmem=0;s.ocAuto=false;set('offset','0 / 0 MHz')`))+
   preference('Refresh','重启或唤醒后自动应用','异常崩溃后自动应用会关闭。',toggle('ocAuto'))),'<p class="warn"><b>超频免责声明</b>　GPU 超频可能导致花屏、驱动重置、崩溃或数据丢失。请逐步验证稳定性，出现异常及时复位。</p>')
}
function reboot(){return row('系统重启',group(select('seconds',['立即','30 秒后','60 秒后']),s.scheduled?act('取消重启',`set('scheduled',false)`):confirmBtn('安排重启','s.scheduled=true')))}

const curves={},temps={},savedCurves={}
const defaults=[
 [30,33,40,49,58,78,89,100],
 [30,40,54,63,71,88,94,100],
 [38,52,68,76,84,97,99,100]
]
function factory(){
 Object.keys(savedCurves).forEach(k=>delete savedCurves[k])
 for(let m=0;m<3;m++)for(let ch=0;ch<channels.length;ch++){
  const k=m+'-'+ch
  temps[k]=[35,45,55,60,65,78,84,90]
  curves[k]=defaults[m].map(v=>Math.min(100,Math.max(s.floor,v+ch*2)))
 }
}
factory()
const fans=()=>channels.slice(0,s.count?3:2)
const fanTemp=[64,52,44], fanSpeed=[2860,2410,2160]
const badge=(t,c='')=>`<small class="tag ${c}">${t}</small>`
function fanDuty(i){
 if(!writable())return [48,40,36][i]
 if(s.max)return 100
 if(!s.custom)return [48,40,36][i]
 if(s.manual)return Math.max(s.floor,s[channels[i]])
 const id=(s.fixed?(s.slot??s.mode):s.mode)+'-'+i
 const x=temps[id],y=curves[id],t=fanTemp[i]
 const j=x.findIndex(v=>v>=t)
 if(Math.max(...fanTemp)>=s.wall)return 100
 if(j<=0)return j===0?y[0]:y.at(-1)
 return Math.round(y[j-1]+(y[j]-y[j-1])*(t-x[j-1])/(x[j]-x[j-1]))
}
function rotors(){
 return '<div class="rotors">'+fans().map((t,i)=>{
  const duty=fanDuty(i)
  return `<div><div class="bar"><b>${t} 风扇</b><strong>${fanTemp[i]} °C</strong></div>
  <div class="fan-readout"><svg viewBox="-42 -42 84 84">
   <circle r="37" stroke="var(--ring-track)" stroke-width="6" fill="none"/>
   <circle r="37" stroke="currentColor" stroke-width="6" pathLength="100" stroke-dasharray="${duty} 100" transform="rotate(-90)" fill="none"/>
   ${Array.from({length:12},(_,n)=>'<path transform="rotate('+30*n+')" fill="currentColor" opacity=".55" d="M-3 -8 Q-13 -18 -5 -28 L5 -28 Q-3 -20 1 -8 Z"/>').join('')}
   <circle r="6" fill="currentColor"/></svg>
   <div><b>${fanSpeed[i]} <small>RPM</small></b><small>占空比　${duty}%</small></div>
  </div></div>`
 }).join('')+'</div>'
}
function cooling(){
 if(!s.count&&s.channel>=2)s.channel=0
 key()
 const ok=writable(),manual=ok&&s.custom&&!s.max
 const bar=`<section class="bar gate ${ecDisabled()}" ${s.untrusted?'inert':''}>${group(icon('Fan'),'<b>自定义风扇</b>',field(ok,toggle('custom')),badge(fanState(),ok?'ok':'warn'))}
 ${blocked()||note(s.custom?'温度保护优先于自动曲线与手动目标。':'固件调速中。开启后可编辑曲线或手动控制。')}
 ${tabs('count',['双风扇','三风扇'])}</section>`
 const controls=ecCard('Fan','风扇控制',rotors(),
  field(manual,sw('手动控制','manual')+field(s.manual,fans().map(k=>row(k+' 目标',range(k,40,s.floor))).join(''))),
  group(field(manual&&s.manual,act('应用',`toast('手动转速已应用')`,'primary')),
   field(ok,act(s.max?'退出满转':'最大转速',`set('max',${!s.max})`,s.max?'on':'')),
   field(manual&&s.manual,act('最小',`fans().forEach(k=>s[k]=s.floor);render()`))),
  row('PCH 温度','56 °C'))
 return stack(bar,'<div class="thermal">'+controls+curveEditor()+stack(profiles(),area('fan-policy',fanParams()))+'</div>')
}
function curvePoints(id){
 return curves[id].map((v,i)=>[10*(temps[id][i]-20),3*(100-v)].join(',')).join(' ')
}
function profiles(){
 return ecCard('Curve','曲线档案',tabs('channel',fans()),...modes.map((name,m)=>{
  const id=m+'-'+s.channel,y=curves[id]
  return act(`<div><b>${name}</b>${m===s.mode?badge('当前'):''}${m===s.slot?badge('编辑'):''}
   <small>${Math.min(...y)} – ${Math.max(...y)} %</small></div>
   <svg viewBox="0 -10 800 260" preserveAspectRatio="none"><polyline points="${curvePoints(id)}" fill="none" stroke="currentColor" stroke-width="2" vector-effect="non-scaling-stroke"/></svg>`,
   `set('slot',${m})`,'profile'+(m===s.slot?' on':''))
 }))
}
const key=()=>get('slot',s.mode)+'-'+get('channel')
function point(i,axis,v,redraw=true){
 const k=key(),x=temps[k],y=curves[k]
 if(axis)x[i]=Math.max((x[i-1]??19)+1,Math.min((x[i+1]??101)-1,Math.round(v)))
 else y[i]=Math.max(s.floor,Math.min(100,Math.round(v)))
 if(redraw)render()
}
function drag(e,i){
 e.preventDefault()
 const r=e.currentTarget.ownerSVGElement.getBoundingClientRect()
 window.onpointermove=ev=>{point(i,true,20+80*(ev.clientX-r.left)/r.width,false);point(i,false,100-80*(ev.clientY-r.top)/r.height)}
 window.onpointercancel=window.onpointerup=()=>{window.onpointermove=window.onpointercancel=window.onpointerup=null}
}
function adjustPoint(){
 const id=key()
 const temperatures=temps[id], duties=curves[id]
 if(temperatures.length>=12)return
 const gaps=temperatures.slice(1).map((v,i)=>v-temperatures[i])
 const index=gaps.indexOf(Math.max(...gaps))
 if(gaps[index]<2)return toast('请先拉开温度间距')
 for(const values of [temperatures,duties]){
  values.splice(index+1,0,Math.round((values[index]+values[index+1])/2))
 }
 render()
 const input=document.querySelectorAll('.points input[aria-label="温度"]')[index+1]
 input?.scrollIntoView({block:'nearest'})
 input?.focus({preventScroll:true})
}
function saveCurve(){
 const id=key()
 savedCurves[id]=[temps[id].slice(),curves[id].slice()]
 render();toast('已保存'+modes[s.slot]+'档曲线')
}
function restoreCurve(){
 const id=key()
 ;[temps[id],curves[id]]=savedCurves[id].map(v=>v.slice())
 render()
}
function copyAll(){
 for(let i=0;i<3;i++)for(const obj of [temps,curves])obj[i+'-'+s.channel]=obj[key()].slice()
}
function removePoint(i){
 const k=key()
 if(temps[k].length<=2)return toast('至少保留两个点')
 temps[k].splice(i,1);curves[k].splice(i,1);render()
}
function curveEditor(){
 const k=key(),a=temps[k],b=curves[k],ok=writable()&&s.custom
 const tint=['var(--cyan)','var(--violet)','var(--ok2)','var(--amber)'][s.channel]
 const chart=`<div class="curve-body" style="--series:${tint}">
  <div class="bar"><small>占空比 %</small><small class="warn">保护墙 ${s.wall} °C</small></div>
  <div class="plot-area">
   <div class="axis-y">${[100,80,60,40,20].map(v=>'<small>'+v+'</small>').join('')}</div>
   <svg class="linechart" viewBox="0 0 800 240" preserveAspectRatio="none">
    <defs><linearGradient id="cool-fill" x2="0" y2="1"><stop stop-color="${tint}" stop-opacity=".25"/><stop offset="1" stop-color="${tint}" stop-opacity="0"/></linearGradient></defs>
    ${[0,60,120,180,240].map(y=>`<path d="M0 ${y}h800" stroke="var(--edge)"/>`).join('')}
    ${modes.map((_,m)=>m===s.slot?'':`<polyline points="${curvePoints(m+'-'+s.channel)}" stroke="var(--muted)" stroke-dasharray="7 6" opacity=".6" fill="none" stroke-width="2"/>`).join('')}
    <path d="M${(s.wall-20)*10} 0v240" stroke="var(--hot)" stroke-dasharray="5 5" stroke-width="2"/>
    <path d="M0 ${(100-s.floor)*3}h800" stroke="var(--ok)" stroke-dasharray="6 4" stroke-width="2"/>
    <polygon points="${10*(a[0]-20)},240 ${curvePoints(k)} ${10*(a.at(-1)-20)},240" fill="url(#cool-fill)"/>
    <polyline points="${curvePoints(k)}" fill="none" stroke="${tint}" stroke-width="2.5" vector-effect="non-scaling-stroke"/>
    ${b.map((v,i)=>`<circle cx="${(a[i]-20)*10}" cy="${(100-v)*3}" r="8" fill="${tint}" ${ok?'style="cursor:grab" onpointerdown="drag(event,'+i+')"':''}><title>${a[i]} °C · ${v}%</title></circle>`).join('')}
   </svg>
  </div><div class="bar axis-x">${[20,40,60,80,100].map(t=>'<small>'+t+'°</small>').join('')}</div></div>`
 const points='<div class="points">'+b.map((v,i)=>`<div>
  <input type="number" aria-label="温度" value="${a[i]}" onchange="point(${i},true,+value)">°
  <input type="range" aria-label="占空比" min="${s.floor}" max="100" value="${v}" oninput="fillRange(this);nextElementSibling.value=value" onchange="point(${i},false,+value)">
  <input type="number" aria-label="占空比数值" value="${v}" onchange="point(${i},false,+value)">%
  <button aria-label="删除点" ${b.length<=2?'disabled':''} onclick="removePoint(${i})">×</button></div>`).join('')+'</div>'
 return ecCard('Curve','曲线编辑器'+badge(modes[s.slot]+' · '+channels[s.channel]),
  group('固定曲线',toggle('fixed'),s.fixed?'固定到'+modes[s.slot]:'跟随'+modes[s.mode]+'模式',s.changed?act('已知晓切换',`set('changed',false)`):''),
  chart,group('<small>灰虚线 · 其他档位</small>',badge('下限 '+s.floor+'%','ok'),ok?'拖动点位调整':'只读预览'),
  field(ok,'<div class="bar point-tools"><small>曲线点位　'+b.length+' / 12</small>'+'<button onclick="adjustPoint()" '+(b.length>=12?'disabled':'')+'>+ 添加点</button>'+'</div>'+points+group(confirmBtn('应用到全部模式','copyAll()','将当前通道的曲线复制到三档。'),act('保存曲线','saveCurve()'),savedCurves[k]?act('撤销修改','restoreCurve()'):'')))
}

function resetFan(){Object.assign(s,{floor:30,gap:3,delay:5,wall:92,fixed:false,slot:s.mode});factory()}
const fanParams=()=>ecCard('Sliders','温控保护','<div class="fan-limits">'+values('',[['floor','转速下限',30,'%',30,60],['gap','温度迟滞',3,'°C',.5,8,.5],['delay','最小写入间隔',5,'秒',2,20],['wall','温度保护墙',92,'°C',60,100]])+'</div>',group(confirmBtn('恢复风扇默认','resetFan()')))
const numbers=(prefix,list)=>'<div class="numeric">'+list.map(([t,v,u],i)=>row(t,`<input type="number" step="any" min="0" value="${get(prefix+i,v)}" onchange="s['${prefix+i}']=Math.max(0,+value)"> ${u}`)).join('')+'</div>'
const effects=['常亮','呼吸','多彩循环','流光溢彩']
const zones=['左区','中区','右区','Logo','尾灯']
const playingLight=()=>s.override?3:s.mode
const lightKey=()=> 'L'+(s.lightSlot??playingLight())+'_'
const currentLight=()=> 'L'+playingLight()+'_'
const lampEffect=(p,z)=>p+(z<3?'effect':z===3?'logoEffect':'tailEffect')
function setEffect(v){
 const p=lightKey(),z=s.zone
 zones.forEach((_,i)=>{if(i===z||s[p+'sync']||(i>=3&&z>=3&&s[p+'lamps']))s[lampEffect(p,i)]=v})
 render()
}
function wheel(e){
 const r=e.currentTarget.getBoundingClientRect(),x=e.clientX-r.left-r.width/2,y=e.clientY-r.top-r.height/2
 const h=(Math.atan2(y,x)/(Math.PI*2)+1.25)%1
 const sat=Math.min(1,Math.hypot(x,y)*2/r.width)
 paint('#'+[0,4,2].map(n=>{
 const k=(n+h*6)%6
 return Math.round(255*(1-sat*Math.max(0,Math.min(k,4-k,1)))).toString(16).padStart(2,'0')
 }).join(''))
}
const lightName=()=>!get(currentLight()+'on',true)?'关闭':s.board?['关闭','低亮','高亮'][get(currentLight()+'level',2)]:effects[get(currentLight()+'effect')]+' · '+get(currentLight()+'brightness',75)+'%'
const baseColors=['#4dd6ff','#668eff','#a18aff','#4dd6ff','#7197ff']
function paint(v){
 if(!/^#[0-9a-f]{6}$/i.test(v))return toast('请输入六位 HEX 色值')
 const p=lightKey()
 zones.forEach((_,i)=>{if(i===s.zone||s[p+'sync']||(s.zone<3?i<3&&s[p+'keys']:i>=3&&s[p+'lamps']))s[p+i]=v})
 render()
}
function lampPreview(zone,color,effect,brightness){
 const logo=zone===3
 const beam='M267 86H27Q17 86 21 94L34 119Q37 126 49 126H228'
 const rear=`
  <path fill="#101115" d="M54 73L63 63H797L806 73Z"/>
  <path fill="url(#rim)" stroke="#15161b" d="M14 87Q10 71 28 71H832Q850 71 846 87L830 125Q827 131 816 131H44Q33 131 30 125Z"/>
  <path fill="#36373b" stroke="#17181c" d="M295 84H565L609 128H251Z"/>
  <g id="rear-vent">
   <path fill="#0b0c11" stroke="#43454c" d="M16 87Q19 82 31 82H294L248 129H44Q34 129 30 121Z"/>
   <path fill="url(#fins)" d="M29 92H258L227 122H48Q40 122 38 116Z"/>
   <path fill="url(#mesh)" stroke="#35363e" d="M29 92H258L227 122H48Q40 122 38 116Z"/>
   <path stroke="#696b72" d="M230 126L273 84M252 127L294 84"/>
   <path d="${beam}" fill="none" stroke="#30323c" stroke-width="5"/>
  </g>
  <use href="#rear-vent" transform="translate(860 0) scale(-1 1)"/>
  <g fill="#08090b" stroke="#85868a" stroke-width="1">
   <circle cx="317" cy="106" r="9" stroke="#202126"/><circle cx="317" cy="106" r="3" stroke-width="3" stroke="#45464a"/>
   <path d="M358 97H389V116H381V121H366V116H358Z"/>
   <path d="M415 100H447V108L442 113H420L415 108Z"/>
   <rect x="473" y="103" width="21" height="7" rx="3.5"/>
   <rect x="518" y="100" width="20" height="13" rx="2"/>
   <path stroke="#505158" stroke-width="2" d="M364 104H383M419 106H443M477 106.5H490M521 105H535"/>
  </g>`
 const lamps=logo?`<g transform="translate(326 -12) scale(.82)" fill="none" stroke="currentColor" stroke-width="27" stroke-linecap="round">
  <circle cx="121" cy="121" r="53.3"/><path d="M144 144L188 188"/></g>`:
  `<path fill="none" stroke="currentColor" stroke-width="3.6" d="${beam}"/><path fill="none" stroke="currentColor" stroke-width="3.6" transform="translate(860 0) scale(-1 1)" d="${beam}"/>`
 return `<div class="lamp-preview"><svg viewBox="0 0 860 190" role="img" aria-label="${logo?'Q 标志灯':'左右尾灯与中央接口'}">
  <defs><linearGradient id="shell" x2="0" y2="1"><stop stop-color="#303a49"/><stop offset="1" stop-color="#10151e"/></linearGradient>
  <linearGradient id="rim" x2="0" y2="1">
   <stop stop-color="#222329"/><stop offset=".18" stop-color="#515157"/><stop offset=".24" stop-color="#17181b"/>
   <stop offset="1" stop-color="#222124"/>
  </linearGradient>
  <pattern id="fins" width="3" height="4" patternUnits="userSpaceOnUse">
   <rect width="3" height="4" fill="#07080b"/><path stroke="#191a20" d="M1 0V4"/>
  </pattern>
  <pattern id="mesh" y="92" width="29" height="30" patternUnits="userSpaceOnUse">
   <path stroke="#36373e" stroke-width="1.8" d="M0 0L29 30M29 0L0 30"/>
   <circle cx="14.5" cy="15" r="1.5" fill="#56575c"/>
  </pattern></defs>
  ${logo?'<g fill="url(#shell)" stroke="#536074"><path d="M266 16H594L606 28V174H254V28Z"/><path d="M254 174H606M268 162H592" stroke="#0a0e16"/></g>':rear}
  <g style="color:${color};opacity:${brightness}"><g class="lamp-light ${effect}">${lamps}</g></g>
 </svg></div>`
}
function lights(){
 if(s.backlight===false)return ecCard('Keyboard','键盘背光',note('此示例机型没有键盘背光。'))
 if(s.board){
  const prefix=currentLight()
  const level=get(prefix+'level',2)
  return ecCard('Keyboard','键盘背光'+badge('仅亮度'),blocked(),
   field(writable(),row('亮度档位',tabs(prefix+'level',['关闭','低亮','高亮']))),
   row('当前亮度',['关闭','低亮','高亮'][level]))
 }
 const slot=get('lightSlot',playingLight()),p=lightKey(),z=get('zone'),c=baseColors.map((v,i)=>get(p+i,v)),ef=get(lampEffect(p,z))
 const effect=['','breathe','cycle','wave'][ef],brightness=get(p+'on',true) ? .18+.0082*get(p+'brightness',75):0

 const labels='Esc F1 F2 F3 F4 F5 F6 F7 F8 F9 F10 F11 F12 PrtSc Del ｀ 1 2 3 4 5 6 7 8 9 0 − + ← Del Tab Q W E R T Y U I O P [ ] ＼ Home Caps A S D F G H J K L : ” Enter ↑ End Shift Z X C V B N M , . / Shift ← ↓ →'.split(' ')
 const keyboard=`<div class="deck ${effect}" ${z>=3?'inert aria-hidden="true"':''} style="opacity:${brightness||.12}">${labels.map((t,i)=>`<button style="color:${s.board?['#30384a','#747f94','#d8e4ff'][get(p+'level',2)]:c[Math.floor(i%15/5)]};--delay:-${i%15/8}s" onclick="set('zone',${s.board?3:Math.floor(i%15/5)})">${t}</button>`).join('')}</div>`
 return stack(ecCard('Keyboard','灯光预览　·　'+[...modes,'自定义'][slot]+'档',blocked(),
 group('灯光总开关',field(writable(),toggle(p+'on',true)),tabs('lightSlot',[...modes,'自定义']),select('board',['三分区 RGB + 灯珠','仅亮度 + 灯珠'])),note('当前生效：'+[...modes,'自定义'][playingLight()]+'档。'+(slot===playingLight()?'调整时同步预览。':'正在编辑其他档案，切到该档后生效。')),
 `<div class="lighting-preview">${keyboard}${z>=3?lampPreview(z,c[z],effect,brightness):''}</div>`,
 group(...zones.map((t,i)=>s.board&&i<3?'':act(`<i style="color:${c[i]}"></i>`+t,`set('zone',${i})`,z===i?'on':'')))),
 field(writable(),grid(ecCard('Sun','亮度与效果',s.board?row('键盘亮度',select(p+'level',['关闭','低亮','高亮'])):row('亮度',range(p+'brightness',75)),group(...effects.map((t,i)=>act(icon(['EffSteady','EffBreath','EffCycle','EffWave'][i])+t,'setEffect('+i+')',get(lampEffect(p,z))===i?'on':''))),
 row('自动熄灭',select(p+'idle',['不自动熄灭','闲置 1 分钟','闲置 3 分钟','闲置 5 分钟','闲置 10 分钟','锁屏 / 睡眠时'])),act('恢复默认',`resetLight('${p}')`)),
 ecCard('EffWave','颜色与联动','<div class="wheel" title="点击取色" onclick="wheel(event)"></div>',row(zones[z],`<input type="color" value="${c[z]}" onchange="paint(value)"><input type="text" maxlength="7" value="${c[z]}" onchange="paint(value)">`),group(...['#ff0000','#ff8000','#ffff00','#00ff00','#00ffff','#0000ff','#8000ff','#ff00ff','#ffffff'].map(v=>act(`<i style="color:${v}"></i>`,`paint('${v}')`))),s.board?'':sw('分区联动',p+'keys'),sw('灯珠联动',p+'lamps'),sw('神光同步',p+'sync')))))
}
function resetLight(p){zones.forEach((_,i)=>s[p+i]='#ffffff');s[p+'logoEffect']=s[p+'tailEffect']=s[p+'effect']=0;s[p+'on']=true;s[p+'brightness']=100;s[p+'level']=2;render()}

function system(){
 const powerInfo=card('Battery','电池与供电'+badge('交流供电','ok'),
  '<div class="charge"><div class="battery"><div></div></div><b>86%</b><span>充电中　+12.4 W</span></div>',
  kv({'电池电压':'15.8 V','剩余容量':'52.46 Wh','满充 / 设计容量':'61 / 65 Wh','健康度':badge('93.8%','ok')}))
 const runtime=card('Net','运行状态与内存网络'+badge('示例快照'),
  grid('<div><h3>内存</h3>'+row('13.6 / 32 GB',mark('42.5%'))+track(42.5)+row('可用内存','18.4 GB')+row('虚拟内存','19.3 / 48 GB')+'</div>',
   '<div><h3>网络</h3>'+row(mark('↓ 4.8 MB/s'),'接收 6.28 GB')+row('<b class="up">↑ 362 KB/s</b>','发送 1.12 GB')+row('累计流量','7.40 GB')+'</div>'),
  '<div class="runtime-footer"><span>开机时长 <b>03:24:10</b></span>'+badge('样例状态正常','ok')+'</div>')
 const prefix='cpu'+get('platform')+get('active')
 const saved=s['saved'+prefix]||{}
 const powerLimits=s.platform?[saved[prefix+'spl']??45,saved[prefix+'sppt']??65,saved[prefix+'fppt']??90]:[saved[prefix+'pl1']??45,saved[prefix+'pl2']??90]
 const cpuInfo=card('Cpu','处理器全量指标'+badge(s.platform?'AMD · 演示':'i7-13620H'),
  kv({'核心温度':mark('64 °C'),'封装功耗':'36 W','处理器占用':'38%','核心频率':'3.72 GHz','核心电压':'1.12 V'}),
  row(s.platform?'SPL / SPPT / FPPT':'PL1 / PL2',s.tuning===false?'固件默认':powerLimits.join(' / ')+' W'),
  row('严重告警阈值',get('guard1',100)+' °C'))
 const gpuInfo=card('Gpu','显卡全量指标'+badge('RTX 4060'),s.gfx===2?note('仅核显模式，独显遥测不可用。'):
  kv({'核心温度':'<b class="up">52 °C</b>','热点温度':gpuHotspot,'显卡功耗':'28 W','核心占用':'24%','核心频率':'1,860 MHz','显存频率':'8,000 MHz','显存占用':'3.1 / 8 GB','电源状态':'P2'}))
 const thermal=ecCard('Fan','风扇与温控全量指标'+badge(fanState()),...fans().map((t,i)=>row(t+' 风扇',fanDuty(i)+'% · '+fanSpeed[i]+' RPM')),
  kv({'PCH 温度':'56 °C','下限 / 迟滞':s.floor+'% / '+s.gap+' °C','保护墙 / 恢复点':s.wall+' / '+(s.wall-s.gap)+' °C','最小写入间隔':s.delay+' 秒'}))
 return stack(grid(powerInfo,runtime,'runtime'),'<div class="three">'+cpuInfo+gpuInfo+thermal+'</div>',storagePanel())
}


const hardwareData=[
 ['Sys','操作系统',{'版本':'Windows 11 专业版','架构':'x64','系统内部版本':'26100','启动方式':'UEFI'}],
 ['Hardware','主板与固件',{'厂商':'COLORFUL','机型':'隐星 G16','模具':'Quanta NL5','BIOS':'UEFI · 示例版本'}],
 ['Cpu','处理器',{'型号':'Intel Core i7-13620H','核心 / 线程':'10 / 16','三级缓存':'24 MB','架构':'x64'}],
 ['Gpu','显示适配器',{'集成显卡':'Intel UHD Graphics','独立显卡':'RTX 4060 Laptop GPU','显存':'8 GB GDDR6','显示器':'2560 × 1600 · 165 Hz'}],
 ['Ram','内存',{'总容量':'32 GB','插槽':'2 / 2','通道 A':'16 GB DDR5','通道 B':'16 GB DDR5'}],
 ['Disk','存储设备',{'设备':'NVMe SSD','容量':'1 TB','分区格式':'GPT','逻辑卷':'C: / D:'}],
 ['Net','网络适配器',{'无线':'Wi-Fi 6','有线':'2.5 GbE','蓝牙':'Bluetooth','连接':'无线网络'}],
 ['Battery','电池',{'设计容量':'65 Wh','满充容量':'61 Wh','健康度':'93.8%','电源':'交流供电'}],
 ['Monitor','屏幕',{'分辨率':'2560 × 1600','刷新率':'165 Hz','宽高比':'16:10'}],
 ['Ec','EC 状态',{'读取状态':'离线样例','写入总闸':'见设置','模式与风扇':'见散热页'}]]
function report(t,data){modal(t,'<textarea readonly rows="14" id="report">'+esc(data)+'</textarea>'+act('复制全文',`copyReport()`,'primary'))}
async function copyReport(){
 const el=$('#report');el.select()
 try{await navigator.clipboard.writeText(el.value);el.after(' 已复制示例文本')}catch{el.after(' 请按 Ctrl+C 复制')}
}
function hardware(){
 const [,,os]=hardwareData[0]
 const order=[2,3,1,4,5,8,6,9]
 const groups=order.concat(s.advanced?[7]:[]).map(i=>{
  const [symbol,label,fields]=hardwareData[i]
  const rows=Object.entries(fields)
  const [[,headline]]=rows.splice(symbol==='Gpu'?1:0,1)
  const details=s.advanced?rows:rows.slice(0,3)
  return `<div class="spec-row">
   <div class="spec-label">${icon(symbol)}${label}</div>
   <div class="spec-body"><h3>${esc(headline)}</h3><dl>${details.map(([key,value])=>
    `<div><dt>${esc(key)}</dt><dd>${esc(value)}</dd></div>`).join('')}</dl></div>
  </div>`
 }).join('')
 const tools=`<div class="bar hardware-tools">
  <small>${s.refreshed?'示例档案已刷新':'整机硬件规格 · 离线快照'}</small>
  ${group(act(s.advanced?'收起进阶信息':'显示进阶信息',`set('advanced',${!s.advanced})`,s.advanced?'on':''),
   act(icon('Refresh')+'重新采集',`set('refreshed',true)`),
   act(icon('Copy')+'复制全部',`report('硬件档案',JSON.stringify(hardwareData,null,2))`))}
 </div>`
 const summary=`<section class="hardware-sheet"><div class="spec-banner">
  <div><h3>${os.版本} <small>Build ${os.系统内部版本}</small></h3>
  <small>${os.架构}　·　${os.启动方式}　·　七彩虹 隐星 G16</small></div>
  <div class="profile-status"><small>本机档案</small><b class="${s.untrusted?'warn':'ok'}">${s.untrusted?'NL5 · 未适配':'NL5 · 已验证'}</b><small>colorful-g16</small></div>
 </div><div class="spec-list">${groups}</div></section>`
 return stack(tools,summary)
}
const storageDevices=[
 {name:'NVMe SSD 1',capacity:'1 TB',health:99,used:417,available:536,
  specs:{'接口 / 介质':'NVMe · SSD','硬盘温度':'41 °C','固件':'DEMO-01'},
  smart:{'累计读取':'31.8 TB','累计写入':'14.2 TB','剩余寿命':'99%','可用备用块':'100%'}},
 {name:'NVMe SSD 2',capacity:'512 GB',health:96,used:284,available:228,
  specs:{'接口 / 介质':'NVMe · SSD','硬盘温度':'38 °C'},
  smart:{'累计读取':'22.8 TB','累计写入':'9.7 TB','剩余寿命':'96%'}},
 {name:'NVMe SSD 3',capacity:'1 TB',used:205,available:748,specs:{'接口 / 介质':'NVMe · SSD'}}
]
function storagePanel(){
 const devices=storageDevices.slice(0,get('diskCount',1))
 const disks=devices.map(disk=>`<div class="storage-device">
  <div class="bar"><h3>${disk.name}　${disk.capacity}</h3>${disk.health==null?'':badge('健康度 '+disk.health+'%','ok')}</div>
  ${row('已使用 '+disk.used+' GB / '+disk.capacity,'剩余 '+disk.available+' GB')}
  ${track(disk.used/(disk.used+disk.available)*100)}
  ${summaryCells(disk.specs)}
  ${Object.keys(disk.smart??{}).length?'<div class="smart-strip">'+summaryCells(disk.smart)+'</div>':''}
 </div>`).join('')
 return card('Disk','存储设备与 SMART'+badge(devices.length+' 块 SSD · 示例'),
  `<div class="storage-pair" data-count="${devices.length}">${disks}</div>`)
}
function summaryCells(items){
 return '<div class="summary-cells">'+Object.entries(items).map(([k,v])=>`<div><small>${k}</small><b>${v}</b></div>`).join('')+'</div>'
}
function adoption(){
 const step=get('adopt')
 const states=['尚未采集','识别机型与原厂软件','观察原厂操作并整理能力','示例报告已生成']
 const stageBar='<div class="adopt-progress">'+states.slice(1).map((t,i)=>
  `<span class="${step>i?'complete':''}" title="${t}"></span>`).join('')+'</div>'
 const actions=group(
  act('只读采集',`s.readonly=true;set('adopt',3)`),
  confirmBtn('启动引导采集','s.readonly=false;s.adopt=1','单独授权采集流程。'),
  field(step===3,group(act('复制摘要',`report('采集报告','离线示例 · 隐星 G16 / 双风扇 / 机型档案待复核')`),done('保存采集包'))))
 const next=[
  '',
  group(act('进入原厂观察',`s.vendor=true;set('adopt',2)`),act('重新检测','render()')),
  act('结束观察并生成报告',`s.vendor=false;set('adopt',3)`),
  s.readonly?'':group(done('提交适配反馈'),confirmBtn('启用并重启','s.adopt=0','确认档案能力及写入风险。'))
 ]
 return card('Hardware','机型适配采集包'+badge(s.untrusted?'未适配':'示例机型已适配',s.untrusted?'warn':'ok'),
  '<div class="adopt-controls"><div>'+note('采集机型信息与示例 EC 快照。分享前检查机器标识、路径和日志。')+'</div>'+actions+'</div>',
  stageBar,row(states[step],step?act('清空进度',`s.vendor=false;set('adopt',0)`):''),
  next[step],sw('预览未适配状态','untrusted'))
}
function diagnostic(){
 const data=['驱动状态　已加载\n管理员　是\nCPU 调校通道　可用','工作集　'+(s.trim?'68':'104')+' MB\n托管堆　22 MB\n线程　18','ACPI　可用\n设备　PNP0C09\n接口状态　只读','EC RAM　示例快照\n0000　00 00 00 00 00 00 00 00\n0008　00 00 00 00 00 00 00 00']
 return grid(card('Ec','只读诊断',group(...['PawnIO','进程内存','ACPI','EC RAM'].map((label,i)=>s.untrusted&&i===3?'<button disabled class="ec-disabled">EC RAM</button>':act(label,`set('diag',${i})`,get('diag')===i?'on':''))),'<pre id="diagnostic-output">'+data[s.diag]+'</pre>',group(done('刷新诊断'),act('回收工作集',`set('trim',true)`),act('复制结果',`report('诊断结果',document.getElementById('diagnostic-output').textContent)`))),
 ecCard('Alert','开发诊断 · 原始 EC 命令',note('仅展示调试入口。命令参数不解析、不传输，不提供真实执行能力。'),row('命令',textBox('cmd')),row('参数',textBox('args')),blocked(),field(writable(),confirmBtn('预览授权流程','s.requested=true','需满足机型信任、管理员权限、写入总闸、命令授权、限速和温控保护。')),s.requested?note('预览结束，未下发命令。'):'' ))
}
function updateStatus(){
 const phase=get('update')
 const status=['待检查','发现可用更新','下载中 '+(s.progress??0)+'%','SHA256 校验通过','模拟安装完成'][phase]
 const action=[
  act('检查更新',`set('update',1)`),
  act('下载安装包','download()','primary'),
  act('取消下载',`clearInterval(downloadTimer);s.progress=0;set('update',0)`),
  confirmBtn('安装并重启','s.update=4','需校验安装包并取得管理员权限。'),
  act('再次检查',`set('update',1)`)
 ][phase]
 return `<div class="update-status"><div class="bar"><div><b>v0.4.0</b> <small>${status}</small></div>${action}</div>${phase===2?track(s.progress):''}</div>`
}
const urls=['https://github.com/czyj1145/Q-Control','https://gitee.com/czyj1145/Q-Control','https://space.bilibili.com/439446505']
function download(){
 s.progress=0;set('update',2)
 downloadTimer=setInterval(()=>{s.progress+=5;if(s.progress>=100){clearInterval(downloadTimer);s.update=3}if(page===7)render()},300)
}
const logGroups=['当天日志','轮转旧档','区间记录','崩溃现场','界面转储','采集包','机型档案']
function logs(){
 const manual=preference('Log',s.record?'手动记录 · 进行中':'手动记录 · 就绪','记录一段运行状态，停止后生成示例记录。',
  act(s.record?'停止并导出':'开始记录','capture()','primary'))+
  (s.last?row('最近导出',act('capture-preview.log',`report('区间导出',events.join(String.fromCharCode(10)))`)):'')
 const automatic=preference('Auto',s.autoLog?'自动记录 · 待触发':'自动记录 · 关闭','高温或新错误触发，温度回落后结束。',toggle('autoLog'))+
  field(s.autoLog,row('触发温度',range('level',90,50,110,'°C')))
 const sizes=[2,8,4,12,24,5,1]
 const total=logGroups.reduce((sum,_,i)=>sum+get('size'+i,sizes[i]),0)
 return card('Log','日志与现场记录'+badge(total+' MB · 示例'),
  sw('写入运行日志','log'),field(s.log,grid('<div class="capture-block">'+manual+'</div>','<div class="capture-block">'+automatic+'</div>')),
  row('最近日志',group(act('打开目录',`report('日志目录 · 示例','logs/　current.log　capture-preview.log　crash.log')`),
   act('崩溃现场',`report('崩溃现场 · 示例','crash.log　上次异常退出 / 恢复状态已记录')`))),
  '<pre class="log-console">'+events.map(event=>esc(event)).slice(-20).join('\n')+'</pre>',
  act('清理日志…','logCleanup()','warn'))
}
function logCleanup(){
 const choices=logGroups.map((name,i)=>
  `<label class="bar log-choice"><span>${name}</span><span>${s['size'+i]} MB <input type="checkbox" ${get('clear'+i,i<5)?'checked':''} onchange="s['clear'+i]=checked"></span></label>`).join('')
 modal('日志清理',choices+group(act('确认清理所选日志',`cleanSelectedLogs()`,'warn')))
}
function cleanSelectedLogs(){
 $('dialog').close()
 logGroups.forEach((_,i)=>{if(s['clear'+i])s['size'+i]=0})
 render()
 toast('已清理所选示例日志')
}
const events=['14:03:10　载入示例机型','14:03:12　监测就绪']
function capture(){s.record=!s.record;if(!s.record)s.last=true;events.push(s.record?'开始区间记录':'导出 capture-preview.log');render()}
function preference(k,title,help,control){
 return `<div class="preference">${icon(k)}<div><b>${title}</b><small>${help}</small></div>${control}</div>`
}
function settings(){
 const about=card('User','关于'+badge('v0.4.0'),
  '<div class="identity"><img src="../../ControlCenter/src/QControl.App/Assets/qcontrol-mark.png"><div><b>Q-Control</b><small>czyj1145 · 隐星 G16</small></div></div>',
  group(...['GitHub','Gitee','哔哩哔哩'].map((t,i)=>act(t,`report('项目地址',urls[${i}])`))),
  updateStatus())
 const checks=[
  ['禁写地址名单','内置禁写项始终保留',true],
  ['机型与能力校验',s.untrusted?'机型未适配':'示例机型已验证',!s.untrusted],
  ['管理员权限','演示已授权',true],
  ['用户写入总闸',s.ec?'允许模拟控制':'关闭 · 只读',s.ec],
  ['Arm 二次授权','高风险操作逐次确认',null],
  ['速率与温控保护','限制写入频率，触墙优先散热',null]]
 const checksCard=card('Shield','EC 写入六道门禁',checks.map(([t,d,v],i)=>
  `<div class="checkpoint"><span class="${v===null?'accent':v?'ok':'warn'}">0${i+1}</span><div><b>${t}</b><small>${d}</small></div></div>`).join(''))
 const ec=ecCard('Ec','EC 写入'+badge(writable()?'模拟可控':'只读',writable()?'ok':'warn'),
  sw('允许向 EC 写入','ec'),blocked(),note('仅影响当前预览，实际硬件写入始终禁用。'))
 const launch=card('Home','启动与窗口'+badge('本地偏好'),
  preference('Window','启动方式','打开程序时显示窗口或进入托盘。',tabs('launch',['显示窗口','静默进托盘'])),
  preference('Power','随 Windows 自动启动','登录后静默进入托盘。',toggle('boot')),
  preference('Home','启动默认页','启动项只记录示例选择。',select('start',['总览','性能','散热','背光','系统','设置'])))
 const ui=card('Layout','界面与按键'+badge(document.documentElement.classList.contains('light')?'日间模式':'夜间模式'),
  preference('Layout','界面语言','预览保留中文。',select('language',['自动 · 跟随系统','简体中文','English'])),
  preference('Sun','外观','跟随系统时自动响应昼夜变化。',tabs('theme',['夜间','日间','跟随系统'])),
  preference('Keyboard','锁定 Win 键','防止游戏时误触。',toggle('lock')),
  preference('Bell','FN 提示条','选择快捷键提示的显示来源。',select('osd',['原厂 + 补背光','只用原厂','只用我们','两边都弹','关闭'])),
  row('提示内容',group(textBox('osdText','已切换至游戏模式'),act('预览 OSD',`toast(s.osd===4?'提示已关闭':s.osdText)`))))
 const vendor=card('Auto','原厂软件'+badge(s.vendor?'运行中':'未运行',s.vendor?'warn':'ok'),
  preference('Auto','抑制原厂开机自启','关闭此项后恢复原厂自启策略。',toggle('suppress')),
  preference('Power','启动时自动退出原厂软件','避免两个控制中心同时访问 EC。',toggle('kill')),
  preference('Ec','模拟原厂进程运行',s.vendor?'全部 EC 通信已暂停。':'当前未检测到原厂进程。',toggle('vendor')),
  row('当前状态',field(s.vendor,confirmBtn('立即退出原厂','s.vendor=false'))))
 return stack('<div class="preferences">'+stack(about,checksCard,area('access',ec))+'<div class="preferences-flow">'+launch+ui+vendor+'</div></div>')
}


// Each primary navigation item renders its whole workspace in one scroll surface.
const area=(name,content)=>`<div class="area" id="${name}">${content}</div>`
function diagnosticsCenter(){
 const unread=2-Number(!!s.ack0)-Number(!!s.ack1)
 const profile=`<div class="diag-pane">
  <div class="bar"><small>机型档案</small>${badge(s.untrusted?'未适配':'已验证',s.untrusted?'warn':'ok')}</div>
  <h3>七彩虹 隐星 G16</h3><small>COLORFUL · Quanta NL5</small>
  <dl class="diag-facts"><div><dt>档案 ID</dt><dd>colorful-g16</dd></div><div><dt>机型</dt><dd>G16</dd></div></dl></div>`
 const instance=`<div class="diag-pane">
  <div class="bar"><small>运行实例</small>${badge('v0.4.0')}</div>
  <dl class="diag-facts"><div><dt>监听端口</dt><dd>8765</dd></div><div><dt>启动时间</dt><dd>14:03:10</dd></div>
  <div><dt>已运行</dt><dd>03:24:10</dd></div><div><dt>写入授权</dt><dd>${writable()?'允许模拟控制':'受限'}</dd></div></dl></div>`
 const runtime=card('Sys','运行与档案状态'+badge('离线预览'),grid(profile,instance))
 const protection=card('Shield','硬件防护'+group(badge(s.guard?'监测中':'已关闭',s.guard?'ok':'warn'),
  act('标为已读',`s.ack0=true;set('ack1',true)`)),
  kv({'能力检测':'PawnIO · NVML · EC','未读事件':unread+' 条','预警阈值':`CPU ${get('guard0',95)} °C · GPU ${get('guard2',85)} °C`,
   '写入权限':writable()?'允许模拟控制':'受限'}))
 return stack(area('diag-status',grid(protection,runtime,'diag-status')),area('diag-adopt',adoption()),
  area('logs',logs()),diagnostic())
}
const workspaces=[
 dash,perf,cooling,lights,
 system,
 hardware,
 diagnosticsCenter,
 settings
]
document.onkeydown=e=>{if(e.key==='Escape'&&heldSecond!==null)releaseSample()}
function sideStatus(){
 const status=(k,t,v,ok)=>`<div>${icon(k)}${t}<b class="${ok?'ok':'warn'}">${v}</b></div>`
 return `<div class="side-status">
 ${status('Hardware','机型',s.untrusted?'未适配':'已验证',!s.untrusted)}
 ${status('Ec','EC 写入',writable()?'允许':'受限',writable())}</div>`
}
const machinePresets=[
 {label:'双风扇 · RGB',count:0,board:0,untrusted:false,backlight:true,mux:true},
 {label:'三风扇 · RGB',count:1,board:0,untrusted:false,backlight:true,mux:true},
 {label:'双风扇 · 仅亮度',count:0,board:1,untrusted:false,backlight:true,mux:true},
 {label:'无背光 · 无显卡切换',count:0,board:0,untrusted:false,backlight:false,mux:false},
 {label:'未适配 · 只读',count:0,board:0,untrusted:true,backlight:true,mux:false}
]
function previewMachine(index){
 const {count,board,untrusted,backlight,mux}=machinePresets[index]
 Object.assign(s,{count,board,untrusted,backlight,mux,ec:!untrusted,
  custom:false,manual:false,max:false,gfx:0,reboot:false,channel:0,zone:0})
 render()
}
function machinePicker(){
 const match=machinePresets.findIndex(p=>p.count===s.count&&p.board===get('board')&&
  p.untrusted===!!s.untrusted&&p.backlight===(s.backlight!==false)&&p.mux===(s.mux!==false))
 return `<label class="machine-picker"><small>机型预览</small>
 <select aria-label="机型预览" onchange="previewMachine(Number(value))">
 ${match<0?'<option selected disabled>自定义能力组合</option>':''}
 ${machinePresets.map((p,i)=>`<option value="${i}" ${i===match?'selected':''}>${p.label}</option>`).join('')}
 </select></label>`
}
function diskPicker(){
 return `<select class="disk-picker" aria-label="示例硬盘数量" onchange="set('diskCount',Number(value))">
  ${['单硬盘','双硬盘','三硬盘'].map((label,i)=>`<option value="${i+1}" ${get('diskCount',1)===i+1?'selected':''}>${label}</option>`).join('')}
 </select>`
}
function changePreviewWindow(action){
 const mode=document.body.dataset.window
 document.body.dataset.window=mode===action?'normal':action
 chromeUI()
}
function windowButtons(){
 const mode=document.body.dataset.window
 const commands=[
  ['minimized',mode==='minimized'?'还原':'最小化','−'],
  ['maximized',mode==='maximized'?'还原':'最大化',mode==='maximized'?'❐':'□'],
  ['closed',mode==='closed'?'重新打开':'关闭',mode==='closed'?'↻':'×']
 ]
 return '<div class="window-buttons" role="group" aria-label="预览窗口控制">'+commands.map(([action,label,glyph])=>
  `<button type="button" aria-label="${label}" title="${label}" onclick="changePreviewWindow('${action}')">${glyph}</button>`
 ).join('')+'</div>'
}
function chromeUI(){
 const menu=pages.map((t,i)=>act(icon(symbols[i])+ `<span>${t}<small>${codes[i]}</small></span>`,`go(${i})`,i===page?'on':''))
 $('nav').innerHTML='<small>监测与控制</small>'+menu.slice(0,4).join('')+'<small>设备与管理</small>'+menu.slice(4,7).join('')
 $('footer').innerHTML=sideStatus()+'<small>v0.4.0　·　离线预览</small><div class="bottom-nav">'+menu[7]+'</div>'
 $('aside').innerHTML=`<h1><em>0${page+1}</em>${pages[page]}<small>${codes[page]}</small></h1><div class="wrap">
 ${machinePicker()}${diskPicker()}
 ${page?'<span class="readout">'+icon('Perf')+modes[s.mode]+'模式</span>':''}
 <span class="readout">${icon('Battery')}86%</span>
 ${themePicker()}${windowButtons()}</div>`
}
function fillRange(el){el.style.setProperty('--progress',100*(el.valueAsNumber-Number(el.min))/(Number(el.max)-Number(el.min))+'%')}
function render(){
 applyTheme()
 if(s.untrusted&&s.diag===3)s.diag=0
 if(s.board&&get('zone')<3)s.zone=3
 chromeUI()
 $('article').dataset.page=page
 $('article').innerHTML=workspaces[page]()
 document.querySelectorAll('input[type=range]').forEach(fillRange)
}
render()
