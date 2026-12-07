let state = {
  dotnetRef: null,
  albumId: null,
  token: null,
  unlock: null,
  guestId: null,
  guestName: 'Guest',
  dragCounter: 0,
  fileInput: null,
  dragBound: false,
  lightboxDotnetRef: null,
  lightboxKeyHandler: null,
  cameraStream: null,
  capturedSelfieBlob: null,
  capturedSelfieUrl: null,
  queue: [],
  activeCount: 0,
  uploadSeq: 0,
  batchErrors: 0,
  sessionId: 0,
  abortControllers: new Set()
};

function clearActiveUploads() {
  state.sessionId++;
  state.queue.length = 0;
  for (const controller of state.abortControllers) {
    try {
      controller.abort();
    } catch {
      // ignore
    }
  }
  state.abortControllers.clear();
}

function ensureGuestId() {
  let id = localStorage.getItem('picme_guest_id');
  if (!id) {
    id = (crypto && crypto.randomUUID)
      ? crypto.randomUUID().replace(/-/g, '')
      : Math.random().toString(36).slice(2) + Date.now().toString(36);
    localStorage.setItem('picme_guest_id', id);
  }
  return id;
}

export function getGuestIdentity() {
  const guestId = ensureGuestId();
  const guestName = localStorage.getItem('picme_guest_name') || 'Guest';
  state.guestId = guestId;
  state.guestName = guestName;
  return { guestId, guestName };
}

export function setGuestName(name) {
  const cleaned = (name || '').trim().slice(0, 80) || 'Guest';
  localStorage.setItem('picme_guest_name', cleaned);
  state.guestName = cleaned;
  return cleaned;
}

export function getUnlockProof(albumId) {
  return sessionStorage.getItem(`picme_unlock_${albumId}`) || null;
}

export function setUnlockProof(albumId, proof) {
  if (proof) {
    sessionStorage.setItem(`picme_unlock_${albumId}`, proof);
    state.unlock = proof;
  }
}

export async function copyText(text) {
  try {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // fallback below
  }
  const ta = document.createElement('textarea');
  ta.value = text;
  ta.style.position = 'fixed';
  ta.style.opacity = '0';
  document.body.appendChild(ta);
  ta.focus();
  ta.select();
  let ok = false;
  try {
    ok = document.execCommand('copy');
  } finally {
    document.body.removeChild(ta);
  }
  return ok;
}

export function init(dotnetRef, albumId, token, unlock, guestName) {
  clearActiveUploads();
  state.dragCounter = 0;
  state.dotnetRef = dotnetRef;
  state.albumId = albumId;
  state.token = token || '';
  state.unlock = unlock || '';
  state.guestId = ensureGuestId();
  state.guestName = guestName || localStorage.getItem('picme_guest_name') || 'Guest';

  if (!state.fileInput) {
    const input = document.createElement('input');
    input.type = 'file';
    input.multiple = true;
    input.accept = 'image/*,.arw';
    input.className = 'hidden';
    input.addEventListener('change', () => {
      if (input.files && input.files.length > 0) {
        enqueueFiles(Array.from(input.files));
        input.value = '';
      }
    });
    document.body.appendChild(input);
    state.fileInput = input;
  }

  if (!state.dragBound) {
    state.dragBound = true;

    window.addEventListener('dragenter', (e) => {
      if (!state.dotnetRef || !hasFiles(e)) return;
      e.preventDefault();
      state.dragCounter++;
      if (state.dragCounter === 1) {
        state.dotnetRef.invokeMethodAsync('SetDragOverlay', true).catch(() => {});
      }
    });

    window.addEventListener('dragover', (e) => {
      if (!state.dotnetRef || !hasFiles(e)) return;
      e.preventDefault();
      if (e.dataTransfer) {
        e.dataTransfer.dropEffect = 'copy';
      }
    });

    window.addEventListener('dragleave', (e) => {
      if (!state.dotnetRef) return;
      if (state.dragCounter > 0) {
        state.dragCounter--;
        if (state.dragCounter === 0) {
          state.dotnetRef.invokeMethodAsync('SetDragOverlay', false).catch(() => {});
        }
      }
    });

    window.addEventListener('drop', (e) => {
      if (!state.dotnetRef) return;
      if (hasFiles(e)) {
        e.preventDefault();
      }
      state.dragCounter = 0;
      state.dotnetRef.invokeMethodAsync('SetDragOverlay', false).catch(() => {});
      const files = e.dataTransfer?.files ? Array.from(e.dataTransfer.files) : [];
      if (files.length > 0) {
        enqueueFiles(files);
      }
    });
  }
}

export function updateContext(token, unlock, guestName) {
  if (token !== undefined && token !== null) state.token = token;
  if (unlock !== undefined && unlock !== null) state.unlock = unlock;
  if (guestName) state.guestName = guestName;
}

export function disposeWorkspace() {
  clearActiveUploads();
  state.dotnetRef = null;
  state.albumId = null;
  state.token = null;
  state.unlock = null;
  state.dragCounter = 0;
  stopCamera();
  clearCapturedSelfie();
  unregisterLightboxKeys();
}

export function pickFiles() {
  if (state.fileInput) {
    state.fileInput.click();
  }
}

function hasFiles(e) {
  const types = e.dataTransfer?.types;
  if (!types) return false;
  return Array.from(types).includes('Files');
}

function enqueueFiles(files) {
  if (!state.albumId || !state.dotnetRef) return;

  const sessionSnapshot = {
    albumId: state.albumId,
    token: state.token,
    unlock: state.unlock,
    guestId: state.guestId || ensureGuestId(),
    guestName: state.guestName || 'Guest',
    sessionId: state.sessionId
  };

  for (const file of files) {
    const id = `u_${++state.uploadSeq}`;
    state.queue.push({ id, file, ...sessionSnapshot });
    state.dotnetRef.invokeMethodAsync('OnUploadStatus', id, file.name, file.size, 'queued', '').catch(() => {});
  }
  pumpQueue();
}

function pumpQueue() {
  while (state.activeCount < 3 && state.queue.length > 0) {
    const item = state.queue.shift();
    if (!item || item.sessionId !== state.sessionId) {
      continue;
    }
    state.activeCount++;
    uploadSingle(item).finally(() => {
      state.activeCount--;
      if (state.queue.length > 0) {
        pumpQueue();
      } else if (item.sessionId === state.sessionId && state.activeCount === 0 && state.dotnetRef) {
        state.dotnetRef.invokeMethodAsync('OnUploadsCompleted').catch(() => {});
      }
    });
  }
}

function toJpegFileName(fileName) {
  const base = (fileName || 'photo').replace(/\.[^.\/\\]+$/, '') || 'photo';
  return `${base}.jpg`;
}

export async function convertFileToJpegFallback(file, quality = 0.92) {
  if (!file) return null;

  const drawToJpegBlob = async (source, width, height) => {
    if (!width || !height) return null;
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;
    ctx.fillStyle = '#FFFFFF';
    ctx.fillRect(0, 0, width, height);
    ctx.drawImage(source, 0, 0, width, height);
    return await new Promise((resolve) => canvas.toBlob(resolve, 'image/jpeg', quality));
  };

  let blob = null;
  if (typeof createImageBitmap === 'function') {
    try {
      const bitmap = await createImageBitmap(file);
      try {
        blob = await drawToJpegBlob(bitmap, bitmap.width, bitmap.height);
      } finally {
        bitmap.close();
      }
    } catch {
      // Fall through to HTMLImageElement decoding (handles SVG and some browser formats)
    }
  }

  if (!blob) {
    const objectUrl = URL.createObjectURL(file);
    try {
      const img = await new Promise((resolve, reject) => {
        const el = new Image();
        el.onload = () => resolve(el);
        el.onerror = () => reject(new Error('Image decode failed'));
        el.src = objectUrl;
      });
      const width = img.naturalWidth || img.width;
      const height = img.naturalHeight || img.height;
      blob = await drawToJpegBlob(img, width, height);
    } catch {
      blob = null;
    } finally {
      URL.revokeObjectURL(objectUrl);
    }
  }

  if (!blob) return null;
  return new File([blob], toJpegFileName(file.name), { type: 'image/jpeg' });
}

async function postPhotoFile(file, item, headers, signal) {
  const formData = new FormData();
  formData.append('files', file, file.name);
  formData.append('guestId', item.guestId);
  formData.append('guestName', item.guestName);

  return await fetch(`/api/albums/${item.albumId}/photos`, {
    method: 'POST',
    headers,
    body: formData,
    signal
  });
}

async function uploadSingle(item) {
  const { id, file, sessionId } = item;
  if (sessionId !== state.sessionId) return;

  if (state.dotnetRef) {
    await state.dotnetRef.invokeMethodAsync('OnUploadStatus', id, file.name, file.size, 'uploading', '').catch(() => {});
  }

  const headers = {
    'X-Requested-With': 'XMLHttpRequest'
  };
  if (item.token) headers['X-Album-Token'] = item.token;
  if (item.unlock) headers['X-Album-Unlock'] = item.unlock;

  const controller = new AbortController();
  state.abortControllers.add(controller);

  try {
    let activeFile = file;
    let resp = await postPhotoFile(activeFile, item, headers, controller.signal);

    // Client-side fallback: if server rejects an unsupported format (e.g. AVIF, SVG, HEIC),
    // convert to generic JPEG in the browser and retry once.
    if (resp.status === 415) {
      if (sessionId !== state.sessionId || controller.signal.aborted) return;
      const converted = await convertFileToJpegFallback(activeFile);
      if (sessionId !== state.sessionId || controller.signal.aborted) return;
      if (converted) {
        activeFile = converted;
        resp = await postPhotoFile(activeFile, item, headers, controller.signal);
      }
    }

    if (sessionId !== state.sessionId || controller.signal.aborted) return;

    if (resp.ok) {
      if (state.dotnetRef) {
        await state.dotnetRef.invokeMethodAsync('OnUploadStatus', id, activeFile.name, activeFile.size, 'done', '').catch(() => {});
      }
      return;
    }

    let message = `Upload failed (${resp.status})`;
    let statusKey = 'error';
    try {
      const json = await resp.json();
      if (json?.message) message = json.message;
      else if (json?.error) message = json.error;
      if (resp.status === 413 || json?.error === 'quota_exceeded') {
        statusKey = 'quota';
      }
    } catch {
      // keep default message
    }

    if (sessionId === state.sessionId && !controller.signal.aborted && state.dotnetRef) {
      await state.dotnetRef.invokeMethodAsync('OnUploadStatus', id, file.name, file.size, statusKey, message).catch(() => {});
    }
  } catch (err) {
    if (sessionId !== state.sessionId || controller.signal.aborted) return;
    if (state.dotnetRef) {
      await state.dotnetRef.invokeMethodAsync('OnUploadStatus', id, file.name, file.size, 'error', err?.message || 'Network error').catch(() => {});
    }
  } finally {
    state.abortControllers.delete(controller);
  }
}

export function downloadZip(albumId, photoIds, token, unlock) {
  const form = document.createElement('form');
  form.method = 'POST';
  form.action = `/api/albums/${albumId}/export-zip`;
  form.style.display = 'none';

  const addField = (name, value) => {
    const input = document.createElement('input');
    input.type = 'hidden';
    input.name = name;
    input.value = value ?? '';
    form.appendChild(input);
  };

  addField('photoIds', (photoIds || []).join(','));
  addField('t', token || '');
  addField('u', unlock || '');

  document.body.appendChild(form);
  form.submit();
  setTimeout(() => {
    if (form.parentNode) form.parentNode.removeChild(form);
  }, 1500);
}

function waitForVideoDimensions(videoEl, timeoutMs = 2500) {
  if (!videoEl || (videoEl.videoWidth > 0 && videoEl.videoHeight > 0)) {
    return Promise.resolve();
  }

  return new Promise((resolve) => {
    let settled = false;
    const finish = () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      videoEl.removeEventListener('loadedmetadata', onReady);
      videoEl.removeEventListener('loadeddata', onReady);
      resolve();
    };
    const onReady = () => {
      if (videoEl.videoWidth > 0 && videoEl.videoHeight > 0) {
        finish();
      }
    };
    const timer = setTimeout(finish, timeoutMs);
    videoEl.addEventListener('loadedmetadata', onReady);
    videoEl.addEventListener('loadeddata', onReady);
  });
}

export async function startCamera(videoEl) {
  stopCamera();
  if (!navigator.mediaDevices?.getUserMedia) {
    return { ok: false, error: 'Camera API is unavailable in this browser context.' };
  }
  try {
    const stream = await navigator.mediaDevices.getUserMedia({
      video: { facingMode: 'user', width: { ideal: 640 }, height: { ideal: 480 } },
      audio: false
    });
    state.cameraStream = stream;
    if (videoEl) {
      videoEl.muted = true;
      videoEl.playsInline = true;
      videoEl.srcObject = stream;
      await videoEl.play().catch(() => {});
      await waitForVideoDimensions(videoEl);
    }
    return { ok: true, error: null };
  } catch (err) {
    return { ok: false, error: err?.message || 'Camera permission denied.' };
  }
}

export function stopCamera(videoEl) {
  if (state.cameraStream) {
    for (const track of state.cameraStream.getTracks()) {
      track.stop();
    }
    state.cameraStream = null;
  }
  if (videoEl && videoEl.srcObject) {
    videoEl.srcObject = null;
  }
}

export function clearCapturedSelfie() {
  if (state.capturedSelfieUrl) {
    try {
      URL.revokeObjectURL(state.capturedSelfieUrl);
    } catch {
      // ignore
    }
    state.capturedSelfieUrl = null;
  }
  state.capturedSelfieBlob = null;
}

export async function captureSelfieFrame(videoEl) {
  if (!videoEl || !videoEl.videoWidth || !videoEl.videoHeight) {
    return {
      ok: false,
      previewUrl: null,
      error: 'Camera is still warming up. Please wait a second and try again.'
    };
  }

  const canvas = document.createElement('canvas');
  canvas.width = videoEl.videoWidth;
  canvas.height = videoEl.videoHeight;
  const ctx = canvas.getContext('2d');
  if (!ctx) {
    return {
      ok: false,
      previewUrl: null,
      error: 'Could not capture photo from camera. Please try again.'
    };
  }

  ctx.drawImage(videoEl, 0, 0, canvas.width, canvas.height);
  const blob = await new Promise((resolve) => canvas.toBlob(resolve, 'image/jpeg', 0.92));
  if (!blob) {
    return {
      ok: false,
      previewUrl: null,
      error: 'Could not capture photo from camera. Please try again.'
    };
  }

  clearCapturedSelfie();
  state.capturedSelfieBlob = blob;
  state.capturedSelfieUrl = URL.createObjectURL(blob);
  return { ok: true, previewUrl: state.capturedSelfieUrl, error: null };
}

export async function matchCapturedSelfie(albumId, token, unlock) {
  if (!state.capturedSelfieBlob) {
    return { ok: false, status: 400, error: 'Please capture a selfie photo first.', matches: [] };
  }
  return await postSelfieBlob(state.capturedSelfieBlob, 'selfie.jpg', albumId, token, unlock);
}

export async function matchFile(inputEl, albumId, token, unlock) {
  const file = inputEl?.files?.[0];
  if (!file) {
    return { ok: false, status: 400, error: 'Please select a selfie photo first.', matches: [] };
  }
  return await postSelfieBlob(file, file.name, albumId, token, unlock);
}

export function getSelectedFileName(inputEl) {
  return inputEl?.files?.[0]?.name || null;
}

async function postSelfieBlob(blob, filename, albumId, token, unlock, allowFallback = true) {
  const formData = new FormData();
  formData.append('selfie', blob, filename);

  const headers = {
    'X-Requested-With': 'XMLHttpRequest'
  };
  if (token) headers['X-Album-Token'] = token;
  if (unlock) headers['X-Album-Unlock'] = unlock;

  try {
    const resp = await fetch(`/api/albums/${albumId}/match-selfie`, {
      method: 'POST',
      headers,
      body: formData
    });

    if (resp.status === 415 && allowFallback) {
      const converted = await convertFileToJpegFallback(blob);
      if (converted) {
        return await postSelfieBlob(converted, converted.name, albumId, token, unlock, false);
      }
    }

    if (resp.ok) {
      const matches = await resp.json();
      return { ok: true, status: resp.status, error: null, matches };
    }

    let message = `Scan failed (${resp.status})`;
    try {
      const err = await resp.json();
      if (err?.message) message = err.message;
      else if (err?.error) message = err.error;
    } catch {
      // ignore
    }
    return { ok: false, status: resp.status, error: message, matches: [] };
  } catch (err) {
    return { ok: false, status: 0, error: err?.message || 'Network error', matches: [] };
  }
}

export function registerLightboxKeys(dotnetRef) {
  unregisterLightboxKeys();
  state.lightboxDotnetRef = dotnetRef;
  state.lightboxKeyHandler = (e) => {
    if (!state.lightboxDotnetRef) return;
    if (e.key === 'Escape' || e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      e.preventDefault();
      state.lightboxDotnetRef.invokeMethodAsync('OnLightboxKey', e.key).catch(() => {});
    }
  };
  document.addEventListener('keydown', state.lightboxKeyHandler);
}

export function unregisterLightboxKeys() {
  if (state.lightboxKeyHandler) {
    document.removeEventListener('keydown', state.lightboxKeyHandler);
    state.lightboxKeyHandler = null;
  }
  state.lightboxDotnetRef = null;
}
