// 与提案 01 共用全部合成数据、状态与交互。只补充视觉层，不请求任何服务。
window.stylePreviewPage = () => {
  const isPerformance = page.value === 'performance';
  const icons = isPerformance ? ['building', 'chart', 'pulse', 'download'] : ['rows','alert','tasks','calc'];
  main.querySelectorAll('.kpis label').forEach((label,i) => {
    label.insertAdjacentHTML('afterbegin', icon(icons[i]));
  });
  if (isPerformance) {
    const panel = document.createElement('section');
    panel.className = 'trend';
    const plot = main.querySelector('.plot');
    plot.before(panel);
    panel.append(panel.previousElementSibling, plot, main.querySelector('.caption'));
    // 同一列用同一比例尺，宽度表示各账户期末净资产占总额的比例。
    const assets = accounts.map(([, ,opening,flow,profit]) => opening + flow + profit);
    const total = assets.reduce((a,b)=>a+b,0);
    main.querySelectorAll('tbody tr').forEach((tr,i) => {
      const share = assets[i] / total * 100;
      const bar = document.createElement('span');
      bar.className = 'weight';
      bar.style.setProperty('--share',share+'%');
      bar.title = '期末净资产占比 '+share.toFixed(2)+'%';
      tr.cells[3].prepend(bar);
    });
  }
  if (page.value === 'overview') {
    main.querySelectorAll('tbody tr').forEach(tr=>{
      const cell = tr.cells[4];
      const status = document.createElement('span');
      status.className = cell.textContent === '已完成' ? 'done' : 'pending';
      status.textContent = cell.textContent;
      cell.replaceChildren(status);
    });
  }
  if (page.value === 'trades') {
    main.querySelectorAll('tbody tr').forEach(tr=>{
      const cell = tr.cells[2];
      const pill = document.createElement('span');
      pill.className = cell.textContent === '买入' ? 'buy' : 'sell';
      pill.textContent = cell.textContent;
      cell.replaceChildren(pill);
    });
  }
};
window.stylePreviewChart = (el, height) => {
  const svg = el.querySelector('svg');
  const line = svg.querySelector('polyline:last-of-type');
  const points = line.getAttribute('points');
  const end = line.points.getItem(line.points.numberOfItems - 1);
  // 面积仅沿原始净值曲线铺色，不对峰谷做插值或移动端点。
  line.insertAdjacentHTML('beforebegin',`<defs><linearGradient id="wash" x2="0" y2="1">
    <stop stop-color="var(--chart)" stop-opacity=".15"/><stop offset="1" stop-color="var(--chart)" stop-opacity="0"/>
    </linearGradient></defs><polygon points="42,${height-32} ${points} ${end.x},${height-32}" fill="url(#wash)"/>`);
  if(el.clientWidth<540) {
    const months = [...svg.querySelectorAll('text')].filter(t=>t.textContent.endsWith('月'));
    months.forEach((t,i)=>{if(i%3)t.remove()});
  }
};
