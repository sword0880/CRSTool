// 仅供设计评审，静态样例不访问业务数据或服务。
const $ = s => document.querySelector(s);
const page = $('#page'), state = $('#state'), main = $('main'), dialog = $('dialog');
const paths = {
 menu:'M3 5h18M3 12h18M3 19h18', minus:'M4 12h16',square:'M4 4h16v16H4z',x:'M4 4l16 16M4 20L20 4',
 home:'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
 chart:'M3 3v18h18M6 15l5-6 4 3 6-8M16 4h5v5',
 upload:'M4 15v5h16v-5M12 16V3m-6 6 6-6 6 6',
 clock:'M3 11a9 9 0 1 1 2 7M3 5v6h6M12 7v5l4 2',
 rows:'M3 4h18v16H3zM3 9h18M3 14h18M9 9v11',
 calc:'M5 2h14v20H5zM8 6h8M8 11h1m3 0h1m3 0h.1M8 15h1m3 0h1m3 0h.1M8 18h1m3 0h1m3 0h.1',
 eye:'M2 12Q12-3 22 12 12 27 2 12zM15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0',
 building:'M2 9l10-6 10 6H2zM5 12v6m5-6v6m4-6v6m5-6v6M2 21h20',
 chat:'M3 4h18v13H9l-6 4zM7 9h10M7 13h6',
 tasks:'M8 5H4v16h16V5h-4M8 3h8v4H8zM8 14l3 3 5-6',
 plugin:'M3 3h7v7H3zM17 2l5 5-5 5-5-5zM3 14h7v7H3zM14 14h7v7h-7z',
 pulse:'M2 12h5l3-8 4 16 3-8h5',
 refresh:'M3 11a9 9 0 0 1 16-5l2 3m0-6v6h-6M21 13A9 9 0 0 1 5 18l-2-3m0 6v-6h6',
 settings:'M9 3h6l1 3 3 1 2 4-2 2v3l-3 3-2 2h-4l-2-2-3-1-2-5 2-3V7l3-1zM15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0',
 lock:'M5 10h14v11H5zM8 10V7a4 4 0 0 1 8 0v3M12 14v3',
 check:'M4 12l5 5L20 6', calendar:'M4 5h16v16H4zM4 10h16M8 3v4M16 3v4',
 down:'M6 9l6 6 6-6', download:'M4 16v5h16v-5M12 3v13m-5-5 5 5 5-5',
 sliders:'M3 7h5m4 0h9M3 17h10m4 0h4M8 4h4v6H8zM13 14h4v6h-4z',
 alert:'M12 3 2 21h20zM12 10v4m0 3v.1',right:'M9 6l6 6-6 6'
};
const icon = key => `<svg class="icon" viewBox="0 0 24 24" aria-hidden="true"><path d="${paths[key]}"/></svg>`;
document.querySelectorAll('[data-icon]').forEach(el=>{
 if(el.closest('nav'))el.title=el.textContent;
 el.insertAdjacentHTML('afterbegin',icon(el.dataset.icon));
});
const btn=(label,action='',cls='')=>`<button class="${cls}" data-action="${action}">${label}</button>`;
const sub=text=>`<span class="sub">${text}</span>`;
const row=(title,hint='',action='')=>`<div class="row"><h2>${title}</h2>${sub(hint)}<div class="push">${action}</div></div>`;
const money=n=>n.toLocaleString('en-US',{minimumFractionDigits:2,maximumFractionDigits:2});
const signed=n=>`<span class="${n>0?'gain':n<0?'loss':''}">${n>0?'+':''}${money(n)}</span>`;
const flow=n=>(n>0?'+':'')+money(n);
const kpi=(label,val,cls='')=>`<div><label>${label}</label><strong class="${cls}">${val}</strong></div>`;
function grid(headers,rows,numeric,short=false){
 const cells=(list,tag)=>list.map((x,i)=>`<${tag} class="${numeric.includes(i)?'num':''}">${x}</${tag}>`).join('');
 return `<div class="grid ${short?'short':''}"><table><thead><tr>${cells(headers,'th')}</tr></thead><tbody>${rows.map((r,i)=>`<tr tabindex="0" data-index="${i}">${cells(r,'td')}</tr>`).join('')}</tbody></table></div>`;
}
const accounts=[
 ['核心组合','富途证券',420000,50000,68432.18,31984.20,0],
 ['成长账户','盈透证券',362000,20000,39800.25,16124.02,8500],
 ['港股账户','富途证券',265000,0,-6820.40,8251.16,0],
 ['稳健组合','华泰证券',186000,-12000,16408.60,28480,0],
 ['指数账户','中信证券',129000,0,8200.25,2150.88,0]
];
const tabs=(labels)=>`<div class="tabs">${labels.map((v,i)=>btn(v,'',i?'':'current')).join('')}</div>`;
function heading(){
 if(page.value==='trades')return '<div class="bar"><h1>交易记录</h1>'+sub(state.value==='normal'?'当前核算结果　/　1,284 笔　·　预览前 36 笔':'当前核算结果')+'</div>';
 if(page.value==='overview')return '<div class="bar"><h1>年度概览</h1><div class="controls">税务年度'+btn('2026 年 '+icon('down'))+'</div></div>';
 return `<div class="bar"><h1>投资绩效</h1><div class="controls">
 ${btn('全部账户 · 5 '+icon('down'),'scope')}
 ${btn(icon('calendar')+' 2026-01-01　至　2026-12-24')}
 ${btn('CNY '+icon('down'))}
 ${btn(icon('sliders')+' 口径','scope')}
 ${btn(icon('refresh')+' 联网更新 / 重算','refresh','primary')}
 ${btn(icon('download')+' 导出','export')}</div></div>`+
 tabs(['绩效工作台','账户汇总','净值与指数','原币资产组成','资料补录','资金流与异常','绩效历史']);
}
function performance(){
 const summary=kpi('期末净资产 · CNY','1,546,020.88')+kpi('区间投资损益',signed(126020.88))+kpi('区间 TWR · 精确','+9.1280%','gain')+kpi('外部净投入','+58,000.00');
 const rows=accounts.map(([name,b,open,net,profit,cash,debt])=>[name,b,money(open),money(open+net+profit),money(cash),money(debt),money(net),signed(profit)]);
 return `<div class="kpis">${summary}</div>
 <div class="row"><h2>净值走势</h2><div class="segment">${btn('净值对比','compare','current')}${btn('净资产','nav')}</div>
 <div class="push legend">当前组合</div><div class="legend bench">沪深 300</div>
 ${btn('指标与依据 '+icon('right'),'metrics','link')}</div>
 <div class="plot"></div><div class="caption sub"></div>`+
 row('分账户表现','5 个账户　·　单位 CNY',btn('查看账户汇总 '+icon('right'),'accounts','link'))+
 grid(['账户别名','券商','期初 NAV','期末 NAV','现金','融资负债','外部净投入','投资损益'],rows,[2,3,4,5,6,7],true);
}
// 示例折线只为比较图表占位和可读性，不能代替实际净值计算。
function chart(){
 const el=$('.plot');if(!el)return;
 const nav=$('[data-action=nav]').classList.contains('current');
 $('.bench').style.display=nav?'none':'flex';
 $('.caption').textContent=nav?'按报告币种 CNY 展示净资产，包含外部资金流的影响。':'起点 100　·　组合采用精确 TWR，沪深 300 为同币种价格回报，不含分红。';
 const w=el.clientWidth,h=el.clientHeight;
 const x=t=>42+(w-115)*t;
 const y=v=>10+(h-42)*(112-v)/16;
 let seed=491;
 function curve(values){
  const result=[];
  for(let i=0;i<144;i++){
   const j=Math.floor(i/6),k=i%6/6;
   seed=seed*16807%2147483647;
   result.push(values[j]*(1-k)+values[j+1]*k+(k?(seed/2147483647-.5)*1.18:0));
  }
  return result.concat(values.at(-1));
 }
 const portfolio=curve([100,101,100.4,102.3,101,99.6,98,100.3,101,103.4,102.5,103.6,105.8,105.3,104.1,105.5,104.6,105.1,107.8,108.5,106.9,108.4,110.1,108.5,109.128]);
 const benchmark=curve([100,100.3,99.1,100.6,99,98.5,96.7,97.9,99.5,100.2,99.1,100.4,101.1,100.8,99.2,101.4,100,100.5,102,102.3,101.4,102.5,104.6,103.2,104.26]);
 const value=n=>nav?136.2+(n-100)*1.840208/0.9128:n;
 const label=n=>value(n).toFixed(2)+(nav?' 万':'');
 const text=(a,b,s,color='#64717b',anchor='middle')=>`<text x="${a}" y="${b}" fill="${color}" text-anchor="${anchor}">${s}</text>`;
 const lines=[112,108,104,100,96].map(n=>`<path d="M42 ${y(n)}H${w-72}" stroke="${n===100?'#c3cbd0':'#e7eaec'}" stroke-dasharray="${n===100?'4 3':'0'}"/>`+text(32,y(n)+4,nav?value(n).toFixed(0)+'万':n,'#66737b','end')).join('');
 const axis=Array.from({length:12},(_,i)=>text(x(i*30.4/357),h-7,(i+1)+'月')).join('');
 function line(data,color,dash){
  const last=data.at(-1),end=y(last),width=dash?1.8:2.4;
  return `<polyline points="${data.map((v,i)=>x(i/144)+','+y(v)).join(' ')}" fill="none" stroke="${color}" stroke-width="${width}" stroke-linejoin="round" stroke-dasharray="${dash}"/><circle cx="${x(1)}" cy="${end}" r="3.5" fill="${color}"/>`+text(w-62,end+4,label(last),dash?'#536477':color,'start');
 }
 el.innerHTML=`<svg width="${w}" height="${h}" font-family="Segoe UI, Microsoft YaHei UI" font-size="12">${lines+axis+(nav?'':line(benchmark,'#8491a1','6 4'))+line(portfolio,'#086b68','0')}<path id="marker" stroke="#8a969e" stroke-dasharray="3 3"/></svg><output hidden></output>`;
 window.stylePreviewChart?.(el, h);
 const tip=el.querySelector('output');
 el.onpointermove=e=>{
  const pos=e.clientX-el.getBoundingClientRect().left;
  const i=Math.max(0,Math.min(144,Math.round((pos-42)/(w-115)*144)));
  $('#marker').setAttribute('d',`M${x(i/144)} 5V${h-28}`);
  tip.hidden=false;tip.style.left=Math.min(w-168,x(i/144)+10)+'px';tip.style.top='8px';
  tip.innerHTML=new Date(Date.UTC(2026,0,1+Math.round(i*357/144))).toISOString().slice(0,10)+'<br>当前组合　'+label(portfolio[i])+(nav?'':'<br>沪深 300　 '+label(benchmark[i]));
 };
 el.onpointerleave=()=>{tip.hidden=true;el.querySelector('#marker')?.removeAttribute('d')};
}

const securities=[['00700','HKD',527.5],['NVDA','USD',132.46],['600519','CNY',1458.6],['AAPL','USD',241.29],['09988','HKD',109.3],['MSFT','USD',462.71],['510300','CNY',3.908],['03690','HKD',96.45],['TSLA','USD',396.36]];
const records=Array.from({length:36},(_,i)=>{
 const [symbol,currency,base]=securities[i%9],sell=[1,4,6,7,10].includes(i%12);
 const price=Number((base*(1+Math.floor(i/9)*.0031)).toFixed(symbol==='510300'?3:2));
 const [account,broker]=accounts[currency==='HKD'?2:currency==='USD'?1:i%2?3:4];
 const quantity=[200,40,100,70,500,25,4000,600,80][i%9],amount=quantity*price,fee=Math.round(amount*.0004*100)/100;
 const time='2026-12-'+[24,23,22,21,18,17,16,15,14][Math.floor(i/4)]+' '+['14:48','13:55','11:20','10:16'][i%4]+':'+String((23+i*17)%60).padStart(2,'0');
 return {symbol,currency,price,sell,account,broker,quantity,amount,fee,time,net:(sell?amount:-amount)-fee};
});
function trades(){
 return grid(['证券','成交时间 ↓','方向','数量','价格','币种','金额','费用','净变动','账户'],
 records.map(r=>[r.symbol,r.time,r.sell?'卖出':'买入',r.quantity.toLocaleString('en-US'),r.price,r.currency,money(r.amount),money(r.fee),flow(r.net),r.account]),[3,4,6,7,8])+'<div class="details"></div>';
}
function selectTrade(tr){
 $('.selected')?.classList.remove('selected');tr.classList.add('selected');
 const r=records[tr.dataset.index];
 $('.details').innerHTML=[['证券',r.symbol],['账户',r.account],['券商',r.broker],['来源文件',r.broker+'_202612_成交明细.xlsx'],['净变动 · '+r.currency,flow(r.net)]].map(([k,v])=>'<div>'+sub(k)+v+'</div>').join('');
}
const historyRows=['富途证券','盈透证券','华泰证券','中信证券','富途证券','华泰证券','盈透证券','中信证券'].map((b,i)=>[b,i<4?'2026':'2025',(i<4?'2026-12-2'+(4-i):'2026-01-1'+(9-i))+'  '+['15:48','11:09','10:24','09:32'][i%4],i===0?'<b class="warn">3 项</b>':'0 项',i===0?'待复核':'已完成','查看结果 ›']);
function overview(){
 const metrics=[['交易记录','1,284','trades'],['待核对','3','review','warn'],['FIFO 匹配明细','896','fifo'],['税务计算','待核对','tax','words']];
 return row('年度税务','2026 年　·　覆盖 4 家券商 / 5 个账户',btn('账户范围 '+icon('down'),'scope','link'))+
 '<div class="kpis">'+metrics.map(([k,v,a,c])=>btn('<label>'+k+icon('right')+'</label><strong class="'+(c||'')+'">'+v+'</strong>',a)).join('')+'</div>'+
 row('证券账户总览','4 家券商　·　5 个账户',btn('查看账户汇总 '+icon('right'),'accounts','link'))+
 row('最近导入','所有年度',btn('查看全部 '+icon('right'),'','link'))+
 grid(['券商','税务年度','导入时间（北京时间）','待核对','任务状态',''],historyRows,[3,5]);
}
let observer, timer;
function render(){
 observer?.disconnect();
 document.querySelectorAll('nav [data-page]').forEach(b=>{
  if(b.dataset.page===page.value)b.setAttribute('aria-current','page');
  else b.removeAttribute('aria-current');
 });
 main.innerHTML=heading();
 if(state.value==='normal'){
  main.insertAdjacentHTML('beforeend',({performance,trades,overview})[page.value]());
  window.stylePreviewPage?.();
  if($('.plot')){observer=new ResizeObserver(chart);observer.observe($('.plot'));chart()}
  if($('.details'))selectTrade($('tr[data-index="3"]'));
 }else{
  const name=page.selectedOptions[0].text;
  const [symbol,title,desc,action]={
   busy:['clock','正在读取'+name+'…','请稍候，完成后将在这里显示结果。',page.value==='performance'?btn('取消操作','normal'):''],
   error:['alert','暂时无法读取'+name,'本次读取失败。请检查数据来源后重试。',btn('重试','normal','primary')],
   empty:['rows','当前范围暂无数据','请检查所选范围，或先导入相关资料。',btn(page.value==='performance'?'查看账户范围':'数据导入',page.value==='performance'?'scope':'','primary')]
  }[state.value];
  main.insertAdjacentHTML('beforeend',`<section class="empty" role="status"><span class="${state.value==='error'?'error':''}">${icon(symbol)}</span><h2>${title}</h2>${sub(desc)}${action}</section>`);
  if(state.value==='busy')main.querySelectorAll('.bar button,.tabs button').forEach(b=>b.disabled=true);
  if(state.value!=='busy'&&$('[data-action=export]'))$('[data-action=export]').disabled=true;
 }
}
function notice(){
 const n=$('#note');n.textContent='仅展示入口，预览不会执行实际业务操作';n.hidden=false;
 clearTimeout(timer);timer=setTimeout(()=>n.hidden=true,1800);
}
function show(title,content){
 $('article').innerHTML='<h2>'+title+'</h2>'+content;
 if(!dialog.open)dialog.showModal();
}
function changePage(value){page.value=value;state.value='normal';render()}
page.onchange=()=>changePage(page.value);state.onchange=render;
$('#toggle').onclick=()=>document.body.classList.toggle('fold');
document.addEventListener('keydown',e=>{
 const tr=e.target.closest('tbody tr');if(!tr)return;
 if(['Enter',' '].includes(e.key)){e.preventDefault();tr.click()}
 if(['ArrowDown','ArrowUp'].includes(e.key)){
  e.preventDefault();const next=e.key==='ArrowDown'?tr.nextElementSibling:tr.previousElementSibling;
  if(next){next.focus();if(page.value==='trades')selectTrade(next)}
 }
});
document.addEventListener('click',e=>{
 const tr=e.target.closest('tbody tr');
 if(tr){
  const i=Number(tr.dataset.index);
  if(page.value==='trades')selectTrade(tr);
  if(page.value==='overview')show('导入任务 · '+historyRows[i][0],'<p>'+historyRows[i].slice(1,5).join('　')+'</p>本页仅预览任务入口。');
  if(page.value==='performance')show(accounts[i][0],'<p>'+accounts[i][1]+'　·　报告币种 CNY</p>区间投资损益　'+signed(accounts[i][4]));
  return;
 }
 const b=e.target.closest('button');if(!b||b.id==='toggle'||b.closest('form'))return;
 if(b.dataset.page)return changePage(b.dataset.page);
 switch(b.dataset.action){
  case 'trades':changePage('trades');break;
  case 'refresh':state.value='busy';render();break;
  case 'normal':state.value='normal';render();break;
  case 'compare':case 'nav':$('.segment .current').classList.remove('current');b.classList.add('current');chart();break;
  case 'metrics':show('指标与依据 · 示例','<p>区间 TWR　<strong>+9.1280%</strong>　精确流量时点</p>按外部流量时点分段计算并链接。缺少流量前后估值时显示“不可计算”。<p>区间投资损益　<strong>+126,020.88 CNY</strong></p>期末净资产 − 期初净资产 − 外部净投入。');break;
  case 'accounts':case 'scope':show('账户范围 · 5 个账户','<p>'+accounts.map(a=>a[0]+'　·　'+a[1]).join('<br>')+'</p>'+(page.value==='performance'?'计算口径　精确流量时点 TWR　　价格回退　3 天':''));break;
  case 'export':show('导出绩效结果','<p>选择导出方式。预览不会生成文件。</p><div class="pair">'+btn('普通 Excel 导出')+btn('加密归档导出')+'</div>');break;
  default:notice();
 }
});
render();
