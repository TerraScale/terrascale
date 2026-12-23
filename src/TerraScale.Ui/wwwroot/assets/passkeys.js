(function () {
  if (!window.PublicKeyCredential || !navigator.credentials) {
    var style = document.createElement('style');
    style.textContent = '[data-passkey-group], [data-passkey-register], [data-action-open="passkey-create"] { display: none !important; }';
    document.head.appendChild(style);
    return;
  }

  document.querySelectorAll('[data-passkey-group]').forEach(function (group) {
    group.hidden = false;
  });

  var suggestion = null;
  var suggesting = false;

  function b64uToBytes(value) {
    var base64 = value.replace(/-/g, '+').replace(/_/g, '/');
    while (base64.length % 4 !== 0) {
      base64 += '=';
    }
    var bin = atob(base64);
    var out = new Uint8Array(bin.length);
    for (var i = 0; i < bin.length; i++) {
      out[i] = bin.charCodeAt(i);
    }
    return out;
  }

  function bytesToB64u(buffer) {
    var bytes = buffer instanceof Uint8Array ? buffer : new Uint8Array(buffer);
    var bin = '';
    for (var i = 0; i < bytes.length; i++) {
      bin += String.fromCharCode(bytes[i]);
    }
    return btoa(bin).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  }

  function setStatus(el, text, isError) {
    if (!el) return;
    el.textContent = text;
    el.hidden = !text;
    el.dataset.tone = isError ? 'err' : 'info';
  }

  function problem(name, text) {
    var error = new Error(text);
    error.name = name;
    return error;
  }

  async function post(url, body, fallback) {
    var res = await fetch(url, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    });
    var json = await res.json().catch(function () { return {}; });
    if (!res.ok) throw problem('Refused', json.message || fallback);
    return json;
  }

  async function signIn(next, extra) {
    var opt = await post('/login/passkey/options', {}, 'Passkeys do not work right now. Use another method.');
    var publicKey = {
      challenge: b64uToBytes(opt.challenge),
      rpId: opt.rpId,
      timeout: opt.timeoutMs || 300000,
      userVerification: opt.userVerification || 'preferred'
    };
    if (opt.allowCredentials && opt.allowCredentials.length > 0) {
      publicKey.allowCredentials = opt.allowCredentials.map(function (c) {
        var item = { id: b64uToBytes(c.id), type: c.type || 'public-key' };
        if (c.transports && c.transports.length > 0) {
          item.transports = c.transports;
        }
        return item;
      });
    }
    var cred = await navigator.credentials.get(Object.assign({ publicKey: publicKey }, extra));
    if (!cred || !cred.response) throw problem('NotAllowedError', '');
    var verify = await post('/login/passkey/verify', {
      next: next,
      challengeId: opt.challengeId,
      credentialId: bytesToB64u(cred.rawId),
      clientDataJson: bytesToB64u(cred.response.clientDataJSON),
      authenticatorData: bytesToB64u(cred.response.authenticatorData),
      signature: bytesToB64u(cred.response.signature),
      userHandle: cred.response.userHandle ? bytesToB64u(cred.response.userHandle) : null
    }, 'This passkey did not work. Use another method.').catch(function (err) {
      err.chosen = true;
      throw err;
    });
    window.location.assign(verify.redirect || next);
  }

  function statusOf(err) {
    if (err && err.name === 'Refused') return err.message;
    if (err && err.name === 'NotAllowedError') return 'No passkey was used. Try again, or use another method.';
    return 'The passkey did not work. Try again, or use another method.';
  }

  async function runLogin(btn) {
    var statusEl = document.getElementById('passkey-login-status');
    if (suggestion) suggestion.abort();
    btn.disabled = true;
    btn.classList.add('is-loading');
    setStatus(statusEl, '', false);
    try {
      await signIn(btn.getAttribute('data-next') || '/app', {});
    } catch (err) {
      setStatus(statusEl, statusOf(err), true);
      btn.disabled = false;
      btn.classList.remove('is-loading');
      btn.focus();
    }
  }

  async function suggest(button) {
    if (suggesting || !window.PublicKeyCredential.isConditionalMediationAvailable) return;
    suggesting = true;
    try {
      if (!await window.PublicKeyCredential.isConditionalMediationAvailable()) return;
      suggestion = new AbortController();
      await signIn(button.getAttribute('data-next') || '/app', { mediation: 'conditional', signal: suggestion.signal });
    } catch (err) {
      if (err && err.name === 'Refused' && err.chosen) setStatus(document.getElementById('passkey-login-status'), err.message, true);
    } finally {
      suggestion = null;
      suggesting = false;
    }
  }

  document.addEventListener('focusin', function (evt) {
    var button = document.querySelector('[data-passkey-login]');
    if (button && !button.disabled && evt.target.matches && evt.target.matches('input[autocomplete~="webauthn"]')) suggest(button);
  });

  var focused = document.activeElement;
  var loginButton = document.querySelector('[data-passkey-login]');
  if (loginButton && focused && focused.matches('input[autocomplete~="webauthn"]')) suggest(loginButton);

  async function runRegister(form) {
    var statusEl = document.getElementById('account-passkey-status');
    var btn = form.querySelector('button[type="submit"]');
    var nameInput = form.querySelector('input[name="name"]');
    var label = nameInput ? nameInput.value.trim() : '';
    if (btn) {
      btn.disabled = true;
      btn.classList.add('is-loading');
    }
    setStatus(statusEl, '', false);
    try {
      var password = form.elements.namedItem('password');
      var code = form.elements.namedItem('code');
      var optRes = await fetch('/auth/passkeys/register/options', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          password: password?.value || null,
          code: code?.value.replace(/\s/g, '') || null
        })
      });
      if (password) password.value = '';
      if (code) code.value = '';
      var opt = await optRes.json().catch(function () { return {}; });
      if (!optRes.ok) {
        setStatus(statusEl, opt.message || 'Could not start passkey registration.', true);
        return;
      }
      var publicKey = {
        challenge: b64uToBytes(opt.challenge),
        rp: { id: opt.rp.id, name: opt.rp.name },
        user: {
          id: b64uToBytes(opt.user.id),
          name: opt.user.name,
          displayName: opt.user.displayName
        },
        pubKeyCredParams: opt.pubKeyCredParams,
        timeout: opt.timeoutMs || 300000,
        attestation: opt.attestation || 'none',
        authenticatorSelection: { residentKey: 'required', requireResidentKey: true, userVerification: 'preferred' }
      };
      if (opt.excludeCredentials && opt.excludeCredentials.length > 0) {
        publicKey.excludeCredentials = opt.excludeCredentials.map(function (c) {
          return { id: b64uToBytes(c.id), type: c.type || 'public-key' };
        });
      }
      var cred = await navigator.credentials.create({ publicKey: publicKey });
      if (!cred || !cred.response) {
        setStatus(statusEl, 'Passkey registration was cancelled.', true);
        return;
      }
      var transports = typeof cred.response.getTransports === 'function' ? cred.response.getTransports() : null;
      var verifyRes = await fetch('/auth/passkeys/register/verify', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          challengeId: opt.challengeId,
          name: label || 'Passkey',
          credentialId: bytesToB64u(cred.rawId),
          clientDataJson: bytesToB64u(cred.response.clientDataJSON),
          attestationObject: bytesToB64u(cred.response.attestationObject),
          transports: transports
        })
      });
      var verify = await verifyRes.json().catch(function () { return {}; });
      if (!verifyRes.ok) {
        setStatus(statusEl, verify.message || 'Could not save passkey.', true);
        return;
      }
      window.location.reload();
    } catch (err) {
      if (err && err.name === 'NotAllowedError') {
        setStatus(statusEl, 'Passkey prompt was dismissed or timed out.', true);
      } else if (err && err.name === 'InvalidStateError') {
        setStatus(statusEl, 'This authenticator already has a passkey for your account. Try a different device or security key.', true);
      } else {
        setStatus(statusEl, 'Passkey registration could not be completed.', true);
      }
    } finally {
      if (btn) {
        btn.disabled = false;
        btn.classList.remove('is-loading');
        btn.focus();
      }
    }
  }

  document.addEventListener('click', function (evt) {
    var btn = evt.target && evt.target.closest ? evt.target.closest('[data-passkey-login]') : null;
    if (!btn) return;
    evt.preventDefault();
    runLogin(btn);
  });

  document.addEventListener('submit', function (evt) {
    var form = evt.target && evt.target.matches && evt.target.matches('[data-passkey-register]') ? evt.target : null;
    if (!form) return;
    evt.preventDefault();
    runRegister(form);
  });
})();
