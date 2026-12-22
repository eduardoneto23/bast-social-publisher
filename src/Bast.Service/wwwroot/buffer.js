'use strict';

// Aba Buffer do painel: conexão, canais, provedores por rede, disjuntor, monitoramento do teste,
// publicações que pedem atenção e publicação de teste com confirmação explícita.
// Usa os blocos do app.js (h, api, act, card, pill, confirmButton, state, render). A chave do Buffer só é
// enviada ao serviço; nenhuma resposta a devolve.

const BUFFER = { data: null, metrics: null, attention: [], settings: null, loadedAt: 0, loading: false, preview: null, error: null };

const ELIGIBILITY = {
  automatico: ['Publicação automática', 'ok'],
  somente_lembrete: ['Só lembrete (manual)', 'warn'],
  indisponivel: ['Indisponível', 'bad'],
};

const CIRCUIT = { Closed: ['Normal', 'ok'], Open: ['Suspenso', 'bad'], HalfOpen: ['Em teste', 'warn'] };

const RECOMMENDATION = {
  migrar: ['Migrar (decisão sua)', 'ok'],
  manter: ['Manter a Meta', 'info'],
  amostra_insuficiente: ['Amostra insuficiente', ''],
};

async function loadBuffer() {
  if (BUFFER.loading) return;
  BUFFER.loading = true;
  try {
    const [data, metrics, attention, settings] = await Promise.all([
      api('/api/buffer/status'), api('/api/providers/metrics'), api('/api/providers/attention'), api('/api/providers/settings'),
    ]);
    Object.assign(BUFFER, { data, metrics, attention, settings, error: null });
    const count = document.getElementById('count-buffer');
    const blocked = attention.filter(a => a.state === 'NeedsReconciliation' || a.state === 'ManualRequired').length;
    count.textContent = blocked ? String(blocked) : '';
    count.className = 'count' + (blocked ? ' alert' : '');
  } catch (error) {
    BUFFER.error = error.message;
  } finally {
    BUFFER.loadedAt = Date.now();
    BUFFER.loading = false;
    if (state.tab === 'buffer') render();
  }
}

async function bufferAct(action, message) {
  await act(async () => {
    const result = await action();
    if (result && result.ok === false) throw new Error(result.message || 'Não foi possível concluir.');
    BUFFER.loadedAt = 0;
    await loadBuffer();
    return result;
  }, message);
}

function renderBuffer() {
  if (Date.now() - BUFFER.loadedAt > 5000) loadBuffer();
  if (!BUFFER.data) return [card('Buffer', h('p', { class: 'muted', text: BUFFER.error || 'Carregando…' }))];

  return [connectionCard(), channelsCard(), routingCard(), monitoringCard(), attentionCard(), testPostCard(), breakerCard(),
    h('p', { class: 'muted small', text: 'O Bast continua dono da fila, dos horários, da aprovação, das legendas e do histórico. O Buffer só entrega. ' +
      'YouTube não passa pelo Buffer; Facebook e Threads continuam desativados.' })];
}

function connectionCard() {
  const { status, health } = BUFFER.data;
  const [label, kind] = status.connected ? ['Conectado', 'ok'] : status.needsReauth ? ['Chave recusada', 'bad'] : status.configured ? ['Incompleto', 'warn'] : ['Desconectado', ''];
  const children = [
    h('div', { class: 'row' },
      h('div', {},
        h('div', { class: 'title', text: status.organizationName ? `Organização: ${status.organizationName}` : 'Buffer' }),
        h('div', { class: 'small muted', text: status.lastValidatedAtUtc ? `Última validação: ${fmtDateTime(status.lastValidatedAtUtc)}` : 'Ainda não validado.' })),
      pill(label, kind)),
  ];
  if (status.lastError) children.push(h('div', { class: 'error-text', text: status.lastError }));
  if (health.lastValidationError && health.lastValidationError !== status.lastError) children.push(h('div', { class: 'error-text', text: health.lastValidationError }));

  if (!status.configured || status.needsReauth) {
    const input = h('input', { type: 'password', name: 'apiKey', autocomplete: 'off', required: true, 'aria-label': 'Chave da API do Buffer', placeholder: 'Chave da API do Buffer' });
    children.push(h('form', {
      class: 'form-actions',
      onsubmit: event => {
        event.preventDefault();
        const apiKey = input.value;
        input.value = '';
        bufferAct(() => api('/api/buffer/connect', 'POST', { apiKey }), 'Buffer conectado.');
      },
    }, input, h('button', { class: 'button primary', type: 'submit', text: 'Conectar' })));
    children.push(h('p', { class: 'small muted', text: 'Crie a chave em publish.buffer.com/settings/api (API Key pessoal). Ela fica cifrada neste computador e nunca é mostrada de volta.' }));
  } else {
    if (status.organizations.length > 1) {
      const select = h('select', { 'aria-label': 'Organização' },
        status.organizations.map(o => h('option', { value: o.id, text: o.name, selected: o.id === status.organizationId })));
      children.push(h('form', {
        class: 'form-actions',
        onsubmit: event => { event.preventDefault(); bufferAct(() => api('/api/buffer/selection', 'PUT', { organizationId: select.value }), 'Organização escolhida.'); },
      }, select, h('button', { class: 'button', type: 'submit', text: 'Usar esta organização' })));
    }

    children.push(h('div', { class: 'form-actions' },
      h('button', { class: 'button', type: 'button', text: 'Testar conexão', onclick: () => bufferAct(() => api('/api/buffer/test', 'POST'), r => r.message) }),
      confirmButton('buffer:disconnect', 'Desconectar',
        BUFFER.data.inFlight ? `${BUFFER.data.inFlight} envio(s) ainda sem resultado. Desconectar assim mesmo?` : 'Desconectar o Buffer? TikTok volta ao Telegram e Instagram à Meta.',
        () => bufferAct(() => api('/api/buffer' + (BUFFER.data.inFlight ? '?force=true' : ''), 'DELETE'), 'Buffer desconectado; redes de volta aos provedores padrão.'))));
  }

  return card('Conexão com o Buffer', ...children);
}

function channelsCard() {
  const { status, channels } = BUFFER.data;
  if (!status.organizationId) return null;
  const relevant = channels.filter(c => c.service === 'tiktok' || c.service === 'instagram');
  const list = relevant.length ? relevant.map(c => {
    const [label, kind] = ELIGIBILITY[c.eligibility] || [c.eligibility, ''];
    const chosen = c.id === status.tikTokChannelId || c.id === status.instagramChannelId;
    return h('div', { class: 'item' },
      h('div', { class: 'row' },
        h('div', {},
          h('div', { class: 'title', text: `${c.service === 'tiktok' ? 'TikTok' : 'Instagram'}: ${c.displayName || c.name}` }),
          h('div', { class: 'small muted', text: `tipo ${c.type}${chosen ? ' · em uso pelo Bast' : ''}${c.hasActiveMemberDevice ? '' : ' · sem celular com o app do Buffer (lembretes não chegam)'}` })),
        pill(label, kind)),
      c.problem ? h('div', { class: 'error-text', text: c.problem }) : null);
  }) : [h('p', { class: 'empty', text: 'Nenhum canal de TikTok ou Instagram nesta organização do Buffer. ' +
    'Conectou os canais no Buffer depois de colar a chave? Clique em "Testar conexão" acima para reler a lista.' })];

  const pick = (service, current, key) => h('select', { name: key, 'aria-label': `Canal do ${service}` },
    h('option', { value: '', text: '— nenhum —', selected: !current }),
    channels.filter(c => c.service === service).map(c => h('option', { value: c.id, text: c.displayName || c.name, selected: c.id === current })));
  const tiktok = pick('tiktok', status.tikTokChannelId, 'tikTokChannelId');
  const instagram = pick('instagram', status.instagramChannelId, 'instagramChannelId');
  return card('Canais no Buffer', ...list,
    h('form', {
      class: 'form-actions',
      onsubmit: event => {
        event.preventDefault();
        bufferAct(() => api('/api/buffer/selection', 'PUT', { tikTokChannelId: tiktok.value, instagramChannelId: instagram.value }), 'Canais salvos.');
      },
    }, h('label', { class: 'field' }, h('span', { text: 'TikTok' }), tiktok), h('label', { class: 'field' }, h('span', { text: 'Instagram' }), instagram),
    h('button', { class: 'button', type: 'submit', text: 'Salvar canais' })));
}

function routingCard() {
  const s = BUFFER.settings;
  if (!s) return null;
  const option = (value, text, current) => h('option', { value, text, selected: value === current });
  const tiktok = h('select', { name: 'tikTokProvider' }, option('Telegram', 'Telegram (assistido, padrão)', s.tikTokProvider), option('Buffer', 'Buffer (teste)', s.tikTokProvider));
  const instagram = h('select', { name: 'instagramProvider' }, option('Meta', 'Meta (conector atual, padrão)', s.instagramProvider), option('Buffer', 'Buffer (experimental)', s.instagramProvider));
  const resend = h('input', { type: 'checkbox', name: 'resend', checked: s.bufferAutoResendAfterVerifiedAbsence });
  const num = (name, value, min, max) => h('input', { type: 'number', name, value: String(value), min: String(min), max: String(max), required: true });
  const fields = {
    mediaRejectedMaxAttempts: num('mediaRejectedMaxAttempts', s.mediaRejectedMaxAttempts, 1, 10),
    mediaRejectedBackoffMinutes: num('mediaRejectedBackoffMinutes', s.mediaRejectedBackoffMinutes, 1, 1440),
    breakerFailureThreshold: num('breakerFailureThreshold', s.breakerFailureThreshold, 1, 50),
    breakerCooldownMinutes: num('breakerCooldownMinutes', s.breakerCooldownMinutes, 1, 1440),
    reconcileMaxHours: num('reconcileMaxHours', s.reconcileMaxHours, 1, 168),
  };
  const field = (label, input) => h('label', { class: 'field' }, h('span', { text: label }), input);
  return card('Provedor por rede',
    h('p', { class: 'small muted', text: 'Vale para os próximos envios. Uma publicação que já começou continua no provedor em que começou: o mesmo vídeo nunca sai por dois provedores.' }),
    h('form', {
      onsubmit: event => {
        event.preventDefault();
        const body = { tikTokProvider: tiktok.value, instagramProvider: instagram.value, bufferAutoResendAfterVerifiedAbsence: resend.checked };
        for (const [key, input] of Object.entries(fields)) body[key] = Number(input.value);
        bufferAct(() => api('/api/providers/settings', 'PUT', body), 'Provedores salvos.');
      },
    },
    h('div', { class: 'grid' }, field('TikTok', tiktok), field('Instagram', instagram),
      field('Mídia recusada: máx. tentativas', fields.mediaRejectedMaxAttempts), field('Mídia recusada: espera (min)', fields.mediaRejectedBackoffMinutes),
      field('Disjuntor: falhas seguidas', fields.breakerFailureThreshold), field('Disjuntor: pausa (min)', fields.breakerCooldownMinutes),
      field('Reconciliação: prazo (h)', fields.reconcileMaxHours)),
    h('label', { class: 'small' }, resend, ' Liberar reenvio pelo Buffer quando duas consultas espaçadas confirmarem que o post não existe (desligado = bloqueia e pergunta a você)'),
    h('div', { class: 'form-actions' }, h('button', { class: 'button primary', type: 'submit', text: 'Salvar' }))));
}

function metricsRow(m) {
  const rate = m.successRate === null || m.successRate === undefined ? '—' : `${Math.round(m.successRate * 100)}%`;
  const categories = Object.entries(m.errorCategories || {}).map(([k, v]) => `${k}: ${v}`).join(', ');
  return h('div', { class: 'item' },
    h('div', { class: 'row' }, h('div', { class: 'title', text: `${m.platform} · ${m.provider}` }), pill(`sucesso ${rate}`, m.successRate >= 0.9 ? 'ok' : m.successRate >= 0.7 ? 'warn' : '')),
    h('div', { class: 'small muted', text:
      `tentadas ${m.attempted} · confirmadas ${m.confirmed} · falhas ${m.failed} · desconhecidas ${m.unknown} · pendentes ${m.pending}` +
      ` · tentativas médias ${m.averageAttempts ?? '—'} · tempo médio ${m.averageMinutesToPublish ?? '—'} min` }),
    h('div', { class: 'small muted', text:
      `intervenção manual ${m.manualInterventions} · duplicidades evitadas ${m.duplicatesPrevented} · falhas de monitoramento ${m.monitoringFailures}` +
      (categories ? ` · erros: ${categories}` : '') }));
}

function monitoringCard() {
  const metrics = BUFFER.metrics;
  if (!metrics) return null;
  const tiktok = metrics.all.filter(m => m.platform === 'TikTok');
  const ig = metrics.instagram;
  const [label, kind] = RECOMMENDATION[ig.recommendation] || [ig.recommendation, ''];
  return card('Monitoramento do teste',
    h('h3', { text: 'TikTok' }),
    tiktok.length ? tiktok.map(metricsRow) : h('p', { class: 'empty', text: 'Sem envios de TikTok registrados.' }),
    h('h3', { text: 'Instagram: Meta x Buffer' }),
    ig.meta ? metricsRow(ig.meta) : h('p', { class: 'empty', text: 'Sem histórico da Meta.' }),
    ig.buffer ? metricsRow(ig.buffer) : h('p', { class: 'empty', text: 'Nenhum envio do Instagram pelo Buffer ainda.' }),
    h('div', { class: 'row' }, h('div', { class: 'small', text: ig.explanation }), pill(label, kind)),
    h('p', { class: 'small muted', text: 'Pendente e desconhecido nunca contam como sucesso. Falha de monitoramento (consulta ao provedor) é contada à parte da falha de publicação.' }));
}

function attentionCard() {
  if (!BUFFER.attention.length) return card('Precisa de atenção', h('p', { class: 'empty', text: 'Nada bloqueado ou aguardando ação.' }));
  return card('Precisa de atenção', BUFFER.attention.map(a => {
    const [label, kind] = PUB_STATE[a.state] || [a.state, ''];
    return h('div', { class: 'item' },
      h('div', { class: 'row' }, h('div', { class: 'title', text: `${a.folder} · ${a.platform} · ${a.provider || 'padrão'}` }), pill(label, kind)),
      h('div', { class: 'small muted', text: [a.providerStatus && `provedor: ${a.providerStatus}`, a.submittedAtUtc && `aceito ${relative(a.submittedAtUtc)}`,
        a.reconcileChecks && `${a.reconcileChecks} consulta(s)`, a.lastCheckedAtUtc && `última ${relative(a.lastCheckedAtUtc)}`].filter(Boolean).join(' · ') }),
      a.lastError ? h('div', { class: 'warn-text', text: a.lastError }) : null,
      providerActions(a));
  }));
}

/** Botões de resolução manual (também aparecem na Fila, na linha da publicação). */
function providerActions(publication) {
  if (publication.state !== 'NeedsReconciliation' && publication.state !== 'ManualRequired') return null;
  const resolve = (resolution, message) => () => bufferAct(() => api(`/api/publications/${publication.id}/resolve`, 'POST', { resolution }), r => r.message || message);
  return h('div', { class: 'form-actions' },
    h('span', { class: 'small', text: 'Confira a rede antes de escolher:' }),
    confirmButton('res-pub:' + publication.id, 'Saiu na rede', 'Confirmar que está publicado?', resolve('published'), 'primary'),
    confirmButton('res-not:' + publication.id, 'Não saiu', 'Confirmar que NÃO foi publicado? Depois use "Tentar de novo".', resolve('not-published')),
    confirmButton('res-cancel:' + publication.id, 'Cancelar esta rede', 'Cancelar esta rede para este vídeo?', resolve('cancel')));
}

function testPostCard() {
  const { status } = BUFFER.data;
  if (!status.connected) return card('Publicação de teste', h('p', { class: 'empty', text: 'Conecte o Buffer e escolha os canais primeiro.' }));
  const candidates = ((state.data && state.data.queue) || []).filter(v => v.state === 'Ready'
    && v.publications.some(p => (p.platform === 'TikTok' || p.platform === 'Instagram') && p.state === 'Scheduled' && !p.attemptCount));
  if (!candidates.length) {
    return card('Publicação de teste', h('p', { class: 'empty', text: 'Nenhum vídeo na fila com TikTok ou Instagram ainda não enviado. A rede precisa estar marcada na Agenda.' }));
  }

  // Mantém a escolha entre os redesenhos do painel (a cada 5 s), senão o seletor voltaria ao primeiro vídeo.
  const chosen = BUFFER.choice || (BUFFER.preview && { videoId: BUFFER.preview.videoId, platform: BUFFER.preview.platform }) || {};
  const video = h('select', { 'aria-label': 'Vídeo', onchange: () => { BUFFER.choice = { videoId: video.value, platform: platform.value }; } },
    candidates.map(v => h('option', { value: v.id, text: v.folderName, selected: v.id === chosen.videoId })));
  const platform = h('select', { 'aria-label': 'Rede', onchange: () => { BUFFER.choice = { videoId: video.value, platform: platform.value }; } },
    ['TikTok', 'Instagram'].map(p => h('option', { value: p, text: p, selected: p === chosen.platform })));
  const children = [
    h('p', { class: 'small muted', text: 'Publica de verdade, na rede escolhida, pelo Buffer. Só a confirmação abaixo libera o envio; nada sai só com a prévia.' }),
    h('form', {
      class: 'form-actions',
      onsubmit: event => {
        event.preventDefault();
        act(async () => { BUFFER.preview = await api('/api/buffer/test-post/preview', 'POST', { videoId: video.value, platform: platform.value }); render(true); });
      },
    }, video, platform, h('button', { class: 'button', type: 'submit', text: 'Ver prévia' })),
  ];

  const preview = BUFFER.preview;
  if (preview) {
    children.push(h('div', { class: 'item' },
      h('div', { class: 'title', text: `Rede: ${preview.platform} · Provedor: ${preview.provider}` }),
      h('div', { class: 'small', text: `Vídeo: ${preview.folder}` }),
      h('div', { class: 'small muted', text: preview.currentScheduleUtc ? `Horário atual desta rede: ${fmtDateTime(preview.currentScheduleUtc)} (só esta rede é antecipada)` : '' }),
      h('div', { class: 'small', text: 'Legenda:' }),
      h('pre', { class: 'caption-preview', text: preview.caption }),
      h('div', { class: 'form-actions' },
        confirmButton('buffer:test-post', 'Confirmar publicação de teste', `Publicar AGORA "${preview.folder}" no ${preview.platform} pelo Buffer com esta legenda?`,
          () => act(async () => {
            const result = await api('/api/buffer/test-post/confirm', 'POST', { videoId: preview.videoId, platform: preview.platform, confirmationToken: preview.confirmationToken, confirm: true });
            BUFFER.preview = null;
            return result;
          }, r => r.message), 'primary'),
        h('button', { class: 'button small', type: 'button', text: 'Descartar prévia', onclick: () => { BUFFER.preview = null; render(true); } }))));
  }

  return card('Publicação de teste', ...children);
}

function breakerCard() {
  const health = (BUFFER.metrics && BUFFER.metrics.health) || [];
  if (!health.length) return null;
  return card('Disjuntor por provedor', health.map(item => {
    const [label, kind] = CIRCUIT[item.circuit] || [item.circuit, ''];
    return h('div', { class: 'item' },
      h('div', { class: 'row' }, h('div', { class: 'title', text: item.provider }), pill(label, kind)),
      h('div', { class: 'small muted', text: [`falhas seguidas ${item.consecutiveFailures}`, item.openUntilUtc && `suspenso até ${fmtDateTime(item.openUntilUtc)}`,
        item.lastSuccessAtUtc && `último sucesso ${relative(item.lastSuccessAtUtc)}`].filter(Boolean).join(' · ') }),
      item.lastError ? h('div', { class: 'small muted', text: `Última falha: ${item.lastError}` }) : null,
      item.circuit !== 'Closed'
        ? h('div', { class: 'form-actions' }, confirmButton('breaker:' + item.provider, 'Retomar envios', `Retomar os envios pelo ${item.provider} agora?`,
          () => bufferAct(() => api(`/api/providers/${encodeURIComponent(item.provider)}/reset-breaker`, 'POST'), 'Envios retomados.'), 'primary'))
        : null);
  }));
}
