(function () {
  'use strict';

  const $ = id => document.getElementById(id);
  const apiPath = 'api/audit-notifications';
  const lanes = { mail: { busy: false }, webhook: { busy: false } };
  let csrfToken;

  const control = (channel, name) => $(`notify-${channel}-${name}`);
  const secretInput = channel => control(channel, channel === 'mail' ? 'password' : 'secret');
  const mailbox = document.createElement('input');
  mailbox.type = 'email';
  const statusLabels = {
    sent: '接收端已确认',
    failed: '投递失败',
    timeout: '请求超时',
    rate_limited: '测试过于频繁，请等 1 分钟后重试',
    disabled: '通知已关闭',
    invalid_recipient: '收件地址无效',
    destination_blocked: '接收地址已被拦截',
    queue_full: '通知队列已满',
    configuration_changed: '配置已变更',
    smtp_dns: '无法解析 SMTP 服务器，请检查服务器地址',
    smtp_connection: '无法连接 SMTP 服务器，请检查地址、端口和网络',
    smtp_tls: 'SMTP 加密连接失败，请核对服务器地址和端口',
    smtp_auth: 'SMTP 登录失败，请检查账号与密码或授权码',
    smtp_sender: 'SMTP 服务器拒绝发件地址，请检查当前账号是否有权使用该地址',
    smtp_recipient: 'SMTP 服务器拒绝收件地址，请检查邮箱和服务器策略',
    smtp_rejected: 'SMTP 服务器拒绝邮件，请检查服务商的发送策略'
  };

  function statusText(channel, status) {
    if (channel === 'mail' && status === 'sent') return 'SMTP 已接收';
    if (/^http_\d{3}$/.test(status)) return `HTTP ${status.slice(5)}`;
    return Object.hasOwn(statusLabels, status) ? statusLabels[status] : '未知结果';
  }

  function setMessage(element, text, kind = '') {
    element.className = kind ? `form-msg ${kind}` : 'form-msg';
    element.textContent = text;
  }

  async function request(path = '', method = 'GET', body) {
    const options = { method, credentials: 'same-origin', cache: 'no-store' };
    if (method !== 'GET') {
      options.headers = { 'Content-Type': 'application/json', 'X-FAS-CSRF': csrfToken };
      options.body = JSON.stringify(body);
    }
    const response = await fetch(apiPath + path, options);
    if (response.status === 401) {
      location.href = 'login.html';
      throw new Error('请重新登录。');
    }
    if (response.status === 204) return;
    const data = await response.json().catch(() => ({}));
    if (!response.ok) {
      const error = new Error(data.detail || data.title || `请求失败（HTTP ${response.status}）`);
      error.code = data.code;
      throw error;
    }
    return data;
  }

  function renderResult(channel, element, result) {
    if (!result) {
      element.textContent = '暂无';
      return;
    }
    const time = new Date(result.at).toLocaleString('zh-CN');
    element.textContent = `${statusText(channel, result.status)} · ${time} · ${result.attempts} 次尝试`;
  }

  function addRoute(channel, route = {}) {
    const row = $('notify-root-template').content.firstElementChild.cloneNode(true);
    const getField = name => row.querySelector(`[data-field="${name}"]`);
    getField('fingerprint').value = route.fingerprint ?? '';
    getField('remark').value = route.remark ?? '';
    if (channel === 'mail') {
      getField('recipient').value = route.recipient ?? '';
    } else {
      row.querySelector('[data-mail-route]').remove();
    }
    row.querySelector('[data-remove]').addEventListener('click', () => row.remove());
    control(channel, 'routes').append(row);
    return getField('fingerprint');
  }

  function readRoutes(channel) {
    return Array.from(control(channel, 'routes').children, row => {
      const value = name => row.querySelector(`[data-field="${name}"]`).value.trim();
      const route = { fingerprint: value('fingerprint'), remark: value('remark') };
      if (channel === 'mail') {
        route.recipient = value('recipient') || null;
      }
      return route;
    });
  }

  function legacyMail() {
    const settings = lanes.mail.settings;
    return settings?.source === 'environment' && settings.hasLegacy;
  }

  function updateMailFields() {
    const login = control('mail', 'user').value.trim();
    mailbox.value = login;
    const loginIsEmail = login !== '' && mailbox.validity.valid;
    const useLoginAsSender = loginIsEmail && !control('mail', 'override').checked;
    const from = control('mail', 'from');
    from.disabled = useLoginAsSender;
    from.required = !useLoginAsSender && control('mail', 'enabled').checked;
    control('mail', 'from-row').classList.toggle('hidden', useLoginAsSender);
    control('mail', 'sender-summary').classList.toggle('hidden', !useLoginAsSender);
    control('mail', 'override-row').classList.toggle('hidden', !loginIsEmail);
    control('mail', 'from-help').textContent = loginIsEmail
      ? '填写邮件服务商允许该账号使用的发件地址。'
      : '登录账号留空或使用非邮箱账号时，需填写发件邮箱。';

    const lane = lanes.mail;
    const keepsPassword = lane.settings?.hasPassword && !lane.takeover && !control('mail', 'clear').checked;
    const hasCredentials = Boolean(login || keepsPassword || secretInput('mail').value);
    const encryption = control('mail', 'encryption');
    const unencrypted = encryption.querySelector('option[value="none"]');
    unencrypted.disabled = hasCredentials;
    unencrypted.hidden = hasCredentials;
    if (hasCredentials && encryption.value === 'none') encryption.value = 'auto';
    const port = Number(control('mail', 'port').value || 587);
    const standardSubmissionPort = [465, 587, 994].includes(port);
    control('mail', 'encryption-row').classList.toggle('hidden', standardSubmissionPort && encryption.value === 'auto');
  }

  function updateControls(channel) {
    const { settings, busy, stale, takeover } = lanes[channel];
    const unavailable = busy || stale || !settings;
    const readOnly = channel === 'mail' && legacyMail() && !takeover;
    control(channel, 'config').disabled = unavailable || readOnly;
    control(channel, 'test-controls').disabled = unavailable || !settings?.testReady;
    if (channel === 'mail') {
      control(channel, 'legacy').classList.toggle('hidden', !legacyMail());
      control(channel, 'import').disabled = unavailable || !settings?.canImport || takeover;
      control(channel, 'takeover').disabled = unavailable;
      control(channel, 'takeover').textContent = takeover ? '取消手动接管' : '手动接管';
      const automatic = settings?.autoNotifyCertificateContacts === true;
      control(channel, 'scope').textContent = automatic
        ? '开启后自动通知所有 SAS 信任根的有效证书联系人。'
        : '当前仅为已添加收件规则的信任根发送审计邮件。';
      control(channel, 'scope-opt-in').classList.toggle('hidden', !settings || automatic || readOnly);
      control(channel, 'route-help').textContent = automatic
        ? '可按根指纹添加备用收件地址。'
        : '可为要通知的信任根添加规则或填写备用收件地址。';
      control(channel, 'add').textContent = automatic ? '添加备用地址' : '添加收件规则';
      updateMailFields();
    }
  }

  function resetSecret(channel) {
    const lane = lanes[channel];
    const hasSecret = !lane.takeover && (channel === 'mail' ? lane.settings.hasPassword : lane.settings.hasSecret);
    const input = secretInput(channel);
    const clear = control(channel, 'clear');
    clear.checked = false;
    clear.disabled = !hasSecret;
    if (channel === 'mail') control(channel, 'clear-row').classList.toggle('hidden', !hasSecret);
    input.disabled = false;
    input.value = '';
    input.placeholder = hasSecret ? '已设置，留空保留' : '';
  }

  function renderResults(channel, settings) {
    renderResult(channel, control(channel, 'delivery'), settings.recentDelivery);
    renderResult(channel, control(channel, 'test-result'), settings.recentTest);
  }

  function renderLane(channel, settings) {
    Object.assign(lanes[channel], { settings, stale: false, takeover: false });
    const status = control(channel, 'status');
    status.textContent = !settings.valid ? '配置失效' : settings.enabled ? '已启用' : '已关闭';
    status.className = !settings.valid ? 'form-msg err' : '';
    control(channel, 'enabled').checked = settings.enabled;
    if (channel === 'mail') {
      control('mail', 'source').textContent = settings.source === 'web' ? '网页' :
        settings.hasLegacy ? '环境变量' : '尚未配置';
      for (const field of ['host', 'port', 'user', 'from', 'server']) {
        control('mail', field).value = settings[field] ?? '';
      }
      const differentSender = Boolean(settings.from && settings.from !== settings.user);
      control('mail', 'override').checked = differentSender;
      control('mail', 'encryption').value = settings.encryption ??
        (settings.startTls === false ? 'none' : settings.startTls === true && settings.host ? 'starttls' : 'auto');
      control('mail', 'expand-scope').checked = false;
    } else {
      control('webhook', 'url').value = settings.url ?? '';
    }
    resetSecret(channel);
    control(channel, 'routes').replaceChildren();
    const routes = channel === 'mail' ? settings.routes : settings.roots;
    for (const route of routes) addRoute(channel, route);
    renderResults(channel, settings);
    updateControls(channel);
  }

  async function getSettings() {
    const data = await request();
    csrfToken = data.csrfToken;
    return data;
  }

  async function refresh() {
    const button = $('notify-refresh');
    const message = $('notify-load-msg');
    button.disabled = true;
    setMessage(message, '正在读取通知状态…');
    try {
      const settings = await getSettings();
      for (const channel of Object.keys(lanes)) {
        if (lanes[channel].busy) continue;
        if (!lanes[channel].settings || lanes[channel].stale) renderLane(channel, settings[channel]);
        else renderResults(channel, settings[channel]);
      }
      setMessage(message, '');
    } catch {
      setMessage(message, '无法读取通知配置，请刷新重试。', 'err');
    } finally {
      button.disabled = false;
    }
  }

  async function runAction(channel, pendingMessage, action) {
    const lane = lanes[channel];
    if (lane.busy || lane.stale || !lane.settings) return;
    const message = control(channel, 'msg');
    lane.busy = true;
    updateControls(channel);
    setMessage(message, pendingMessage);
    try {
      await action(message);
    } catch (error) {
      setMessage(message, error.message || '请求失败，请重试。', 'err');
    } finally {
      lane.busy = false;
      updateControls(channel);
    }
  }

  async function refreshAfterSave(channel, message, text) {
    secretInput(channel).value = '';
    try {
      const settings = await getSettings();
      renderLane(channel, settings[channel]);
      setMessage(message, text, 'ok');
    } catch {
      lanes[channel].stale = true;
      setMessage(message, '配置已保存，点击「刷新通知状态」重新读取配置。', 'err');
    }
  }

  function addSecret(channel, body, key) {
    if (control(channel, 'clear').checked) body[key] = '';
    else if (secretInput(channel).value) body[key] = secretInput(channel).value;
  }

  function saveMail() {
    const value = field => control('mail', field).value.trim();
    const body = {
      enabled: control('mail', 'enabled').checked,
      host: value('host'),
      port: Number(value('port') || 587),
      encryption: value('encryption'),
      user: value('user'),
      from: control('mail', 'from').disabled ? null : value('from') || null,
      server: value('server'),
      routes: readRoutes('mail')
    };
    if (legacyMail()) {
      if (!lanes.mail.takeover || !confirm('确认用当前表单接管邮件配置？保存后由网页管理整份配置。')) return;
      body.takeover = true;
    }
    if (control('mail', 'expand-scope').checked) body.autoNotifyCertificateContacts = true;
    addSecret('mail', body, 'password');
    runAction('mail', '正在保存邮件配置…', async message => {
      await request('/mail', 'PUT', body);
      await refreshAfterSave('mail', message, '邮件配置已生效。');
    });
  }

  function saveWebhook() {
    const body = {
      enabled: control('webhook', 'enabled').checked,
      url: control('webhook', 'url').value.trim(),
      roots: readRoutes('webhook')
    };
    addSecret('webhook', body, 'secret');
    runAction('webhook', '正在保存 Webhook 配置…', async message => {
      try {
        await request('/webhook', 'PUT', body);
      } catch (error) {
        if (error.code !== 'private_destination_confirmation_required') throw error;
        if (!confirm(`${error.message}\n确认授权 FAS 向该内网接收器发起 HTTPS 请求？`)) {
          setMessage(message, '已取消保存。');
          return;
        }
        await request('/webhook', 'PUT', { ...body, allowPrivate: true });
      }
      await refreshAfterSave('webhook', message, 'Webhook 配置已生效。');
    });
  }

  control('mail', 'import').addEventListener('click', () => {
    if (!confirm('确认导入整份环境变量配置并改用网页管理？')) return;
    runAction('mail', '正在导入邮件配置…', async message => {
      await request('/mail/import', 'POST', {});
      await refreshAfterSave('mail', message, '已导入环境变量配置，并切换到网页管理。');
    });
  });
  control('mail', 'takeover').addEventListener('click', () => {
    const lane = lanes.mail;
    if (lane.takeover) {
      renderLane('mail', lane.settings);
      setMessage(control('mail', 'msg'), '');
      return;
    }
    lane.takeover = true;
    resetSecret('mail');
    updateControls('mail');
    setMessage(control('mail', 'msg'), '请填写完整的网页配置，保存后接管。SMTP 凭据需重新输入。');
  });

  for (const field of ['port', 'user', 'password']) {
    control('mail', field).addEventListener('input', updateMailFields);
  }
  for (const field of ['enabled', 'override', 'encryption']) {
    control('mail', field).addEventListener('change', updateMailFields);
  }

  for (const [channel, save] of Object.entries({ mail: saveMail, webhook: saveWebhook })) {
    control(channel, 'form').addEventListener('submit', event => {
      event.preventDefault();
      save();
    });
    control(channel, 'add').addEventListener('click', () => addRoute(channel).focus());
    control(channel, 'clear').addEventListener('change', event => {
      const input = secretInput(channel);
      input.disabled = event.target.checked;
      if (input.disabled) input.value = '';
      if (channel === 'mail') updateMailFields();
    });
    control(channel, 'test-form').addEventListener('submit', event => {
      event.preventDefault();
      const body = channel === 'mail' ? { recipient: control(channel, 'test-recipient').value.trim() } : {};
      runAction(channel, '正在发送测试…', async message => {
        const result = await request(`/${channel}/test`, 'POST', body);
        renderResult(channel, control(channel, 'test-result'), result);
        setMessage(message, `测试结果 · ${statusText(channel, result.status)}`, result.status === 'sent' ? 'ok' : 'err');
      });
    });
  }

  $('notify-refresh').addEventListener('click', refresh);
  refresh();
})();
