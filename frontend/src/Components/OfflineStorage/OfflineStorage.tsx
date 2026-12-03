import React, { useCallback, useEffect, useRef, useState } from 'react';
import FieldSet from 'Components/FieldSet';
import Button from 'Components/Link/Button';
import styles from './OfflineStorage.css';

type Props = {
  app: 'sonarr' | 'radarr' | 'lidarr';
  itemId: number;
  externalId: string;
};
type Unit = { kind: string; title: string; season?: string; album?: string };
type Item = {
  id: string;
  title: string;
  unit: Unit;
  bytes: number;
  available: boolean;
  reason: string;
};
type Receipt = {
  receipt_id: string;
  unit: Unit;
  disk: string;
  bytes: number;
  verified_at: number;
};
type Target = 'plex' | 'both' | 'disks';
type Place = {
  id: string;
  unit: Unit;
  bytes: number;
  online: boolean | null;
  disks: string[];
  verified_at: number | null;
  reason: string;
  target: Target | null;
  removal?: 'absent' | 'off' | 'on';
  wait?: string;
};
type Selection = {
  operation: 'location' | 'restore';
  id: string;
  label: string;
  itemIds?: string[];
  excluded?: string[];
  target?: Target;
  scope?: 'unit' | 'title';
};
type Job = {
  request_id: string;
  state: string;
  stage?: string;
  reason?: string;
  disk?: string;
  progress?: { stage: string; bytes_done: number; bytes_total: number };
};
type Queue = {
  request_id: string;
  operation: string;
  unit: Unit;
  cancel_requested: boolean;
};
type View = {
  schema: string;
  source: { app: string; id: number; external_id: string };
  revision: string;
  locations_revision: string;
  location_items: Place[];
  csrf_token: string;
  catalog_stale: boolean;
  ready: boolean;
  reason: string;
  items: Item[];
  receipts: Receipt[];
  requests: Queue[];
  jobs: Job[];
  source_status: { available?: boolean; reason?: string };
};
const terminal = new Set(['complete', 'stored', 'restored', 'cancelled']);
const base = 'https://backups.blaha.io';

function label(unit: Unit) {
  return unit.season || unit.album || unit.title;
}

function size(bytes: number) {
  return bytes >= 1024 ** 3
    ? `${(bytes / 1024 ** 3).toFixed(1)} GiB`
    : `${Math.ceil(bytes / 1024 ** 2)} MiB`;
}

const choices: Record<Target, string> = {
  plex: 'Plex only',
  both: 'Plex + extra copy on a disk',
  disks: 'Move to a disk (frees Plex space)',
};

// Two different marks with two different statuses: an extra copy never leaves
// Plex; a move is meant to. "Moved" is only said once Plex no longer has it.
function where(place: Place, queued: boolean) {
  const disk = place.disks.join(', ');
  let plex = '';
  if (place.online !== null) {
    plex = place.online ? ' · also on Plex' : ' · not on Plex';
  }
  if (place.target === 'both') {
    return disk
      ? `Extra copy on ${disk}${
          place.online === false ? ' · Plex copy is missing' : plex
        }`
      : 'Extra copy requested · waiting to be copied';
  }
  if (place.target === 'disks') {
    if (!disk) {
      return 'Move requested · waiting to be copied';
    }
    if (place.online === false) {
      return `Moved to ${disk} · not on Plex`;
    }
    // Only a current catalog can say the item is still there.
    const still = place.online === true ? ' · still on Plex' : '';
    if (place.removal === 'absent') {
      return `Copied to ${disk}${still} · removal is not installed yet`;
    }
    if (place.removal === 'off') {
      return `Copied to ${disk}${still} · removal is switched off`;
    }
    return place.wait
      ? `Copied to ${disk} · removal from Plex is waiting · ${place.wait}`
      : `Copied to ${disk} · waiting to be removed from Plex`;
  }
  if (disk) {
    return `Copy on ${disk}${plex}`;
  }
  if (queued) {
    // Asked for with the older button, before the two marks existed.
    return 'Copy to a disk is queued · not marked as extra copy or move';
  }
  return place.online === false
    ? place.reason || 'Not complete on Plex'
    : 'On Plex only';
}

const wholes: Record<string, string> = { sonarr: 'show', lidarr: 'artist' };
const questions: Record<Target, (name: string) => string> = {
  both: (name) =>
    `Keep ${name} on Plex and add an extra copy on a storage disk?`,
  disks: (name) => `Move ${name} to a storage disk?`,
  plex: (name) => `Keep ${name} on Plex only?`,
};
const effects: Record<Target, string> = {
  both: 'Nothing is removed from Plex. This is marked as an extra copy, never as a move.',
  disks:
    'It is copied and verified first. It is deleted from Plex storage only when removal is installed and switched on at backups.blaha.io; until then it stays on Plex and shows as copied.',
  plex: 'Copies still waiting in the queue are cancelled. A copy already on a disk stays there.',
};

function StoragePanel({ app, itemId, externalId }: Props) {
  const [view, setView] = useState<View | null>(null);
  const [error, setError] = useState('');
  const [mutationError, setMutationError] = useState('');
  const [login, setLogin] = useState(false);
  const [busy, setBusy] = useState(false);
  const [selection, setSelection] = useState<Selection | null>(null);
  const serial = useRef(0);
  const mounted = useRef(true);
  const active = useRef<AbortController | null>(null);
  const url = `${base}/api/arr/${app}/items/${itemId}`;
  const query = `?external_id=${encodeURIComponent(externalId)}`;

  const request = useCallback(
    async (operation?: string, body?: object, current?: View) => {
      const turn = ++serial.current;
      active.current?.abort();
      const controller = new AbortController();
      active.current = controller;
      const timeout = window.setTimeout(() => controller.abort(), 15000);
      try {
        const response = await fetch(
          `${url}${operation ? `/${operation}` : ''}${query}`,
          {
            method: operation ? 'POST' : 'GET',
            credentials: 'include',
            redirect: 'error',
            cache: 'no-store',
            signal: controller.signal,
            headers:
              operation && current
                ? {
                    'Content-Type': 'application/json',
                    'X-CSRF-Token': current.csrf_token,
                    'If-Match':
                      operation === 'location'
                        ? current.locations_revision
                        : current.revision,
                  }
                : {},
            body: operation ? JSON.stringify(body) : undefined,
          }
        );
        if (!mounted.current || turn !== serial.current) {
          return;
        }
        setLogin(response.status === 401);
        if (!response.ok) {
          const messages: Record<number, string> = {
            401: 'Sign in to manage offline storage.',
            409: 'The queue changed. Refresh before retrying.',
            422: 'This selection is no longer available. Refresh before retrying.',
          };
          const text =
            messages[response.status] ||
            'Offline storage is unavailable. Your saved requests are retained.';
          throw new Error(text);
        }
        const data: View = await response.json();
        if (!mounted.current || turn !== serial.current) {
          return;
        }
        if (
          data.schema !== 'offline-arr-view/1' ||
          data.source?.app !== app ||
          data.source?.id !== itemId ||
          data.source?.external_id !== externalId ||
          !Array.isArray(data.items) ||
          !Array.isArray(data.location_items) ||
          typeof data.locations_revision !== 'string' ||
          !Array.isArray(data.receipts) ||
          !Array.isArray(data.requests) ||
          !Array.isArray(data.jobs)
        ) {
          throw new Error('Offline storage returned an invalid response.');
        }
        setView(data);
        setError('');
        if (operation) {
          setSelection(null);
          setMutationError('');
        }
      } catch (cause) {
        if (mounted.current && turn === serial.current) {
          const report = operation ? setMutationError : setError;
          report(
            cause instanceof Error && cause.name !== 'AbortError'
              ? cause.message
              : 'Offline storage did not respond. Refresh to check your request.'
          );
        }
      } finally {
        window.clearTimeout(timeout);
      }
    },
    [app, itemId, externalId, url, query]
  );

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      active.current?.abort();
    };
  }, []);

  useEffect(() => {
    if (busy) {
      return;
    }
    request();
    const timer = window.setInterval(() => request(), 20000);
    return () => window.clearInterval(timer);
  }, [busy, request]);

  const send = useCallback(
    async (operation: string, body: object) => {
      if (!view || busy) {
        return;
      }
      setBusy(true);
      await request(operation, body, view);
      if (mounted.current) {
        setBusy(false);
      }
    },
    [view, busy, request]
  );

  const jobs = new Map(view?.jobs.map((job) => [job.request_id, job]) || []);
  const pending =
    view?.requests.filter(
      (row) => !terminal.has(jobs.get(row.request_id)?.state || 'queued')
    ) || [];
  const disabled = busy || !!error;
  const places = view?.location_items || [];
  const eligible = places.filter(
    (place) => place.online === true || place.disks.length > 0
  );
  const whole = wholes[app] || '';
  let selectionValid = true;
  if (selection?.operation === 'location') {
    const ids = selection.itemIds || [];
    selectionValid =
      ids.length > 0 &&
      ids.every((id) => eligible.some((place) => place.id === id)) &&
      (selection.scope === 'unit' ||
        (view?.catalog_stale === false && eligible.length === ids.length));
  } else if (selection) {
    selectionValid = !!view?.receipts.some(
      (receipt) => receipt.receipt_id === selection.id
    );
  }

  const chooseLocation = useCallback(
    (event: React.ChangeEvent<HTMLSelectElement>) => {
      const target = event.currentTarget.value as Target;
      const id = event.currentTarget.dataset.item || '';
      if (!view || !(target in choices)) {
        return;
      }
      const all = view.location_items;
      const rows = all.filter(
        (place) =>
          (id === 'title' || place.id === id) &&
          (place.online === true || place.disks.length > 0)
      );
      if (rows.length) {
        setMutationError('');
        setSelection({
          operation: 'location',
          id,
          target,
          scope: id === 'title' ? 'title' : 'unit',
          itemIds: rows.map((place) => place.id),
          label:
            id === 'title'
              ? `this ${wholes[app] || 'title'} (${rows.length} of ${
                  all.length
                }, ${size(rows.reduce((sum, place) => sum + place.bytes, 0))})`
              : label(rows[0].unit),
          excluded:
            id === 'title'
              ? all
                  .filter((place) => !rows.includes(place))
                  .map((place) => label(place.unit))
              : [],
        });
      }
    },
    [view, app]
  );

  const refresh = useCallback(() => {
    setMutationError('');
    setSelection(null);
    request();
  }, [request]);
  const back = useCallback(() => {
    setSelection(null);
  }, []);
  const chooseRestore = useCallback(
    (event: React.SyntheticEvent) => {
      const id = (event.currentTarget as HTMLElement).dataset.receipt;
      const selected = view?.receipts.find(
        (receipt) => receipt.receipt_id === id
      );
      if (selected) {
        setMutationError('');
        setSelection({
          operation: 'restore',
          id: selected.receipt_id,
          label: `${label(selected.unit)} from ${selected.disk}`,
        });
      }
    },
    [view]
  );
  const cancel = useCallback(
    (event: React.SyntheticEvent) => {
      const id = (event.currentTarget as HTMLElement).dataset.request;
      if (id) {
        send('cancel', { request_id: id });
      }
    },
    [send]
  );
  const confirm = useCallback(() => {
    if (selection && selectionValid) {
      send(
        selection.operation,
        selection.operation === 'location'
          ? {
              target: selection.target,
              item_ids: selection.itemIds,
              scope: selection.scope,
            }
          : { receipt_id: selection.id }
      );
    }
  }, [selection, selectionValid, send]);

  return (
    <FieldSet legend="Offline disk storage">
      <div className={styles.panel}>
        <p>
          Choose where this is kept. An extra copy stays on Plex and is also put
          on a storage disk, for things that are hard to replace. A move goes to
          a storage disk to free Plex space.
        </p>
        <Button isDisabled={busy} onPress={refresh}>
          Refresh storage status
        </Button>
        {error ? <p role="alert">{error}</p> : null}
        {mutationError ? <p role="alert">{mutationError}</p> : null}
        {login ? (
          <p>
            <a
              href="https://blaha.io"
              target="_blank"
              rel="noopener noreferrer"
            >
              Sign in to blaha.io
            </a>
            , then refresh this panel.
          </p>
        ) : null}
        {!view && !error ? <p role="status">Loading offline storage…</p> : null}
        {view ? (
          <>
            {!view.ready ? (
              <p role="status">
                {view.reason ||
                  'Requests can be queued; the transfer service is not ready yet.'}
              </p>
            ) : null}
            {view.catalog_stale ? (
              <p>
                Online inventory is being refreshed. Existing disk copies remain
                listed below.
              </p>
            ) : null}
            {view.items.length === 0 ? (
              <p>
                {view.source_status?.reason ||
                  'No complete online unit is currently available to store.'}
              </p>
            ) : null}
            {whole && eligible.length > 0 ? (
              <p>
                <label>
                  Entire {whole}{' '}
                  <select
                    aria-label={`Entire ${whole} storage choice`}
                    data-item="title"
                    value=""
                    disabled={disabled || view.catalog_stale}
                    onChange={chooseLocation}
                  >
                    <option value="">Choose for all {eligible.length}…</option>
                    <option value="plex">{choices.plex}</option>
                    <option value="both">{choices.both}</option>
                    <option value="disks">{choices.disks}</option>
                  </select>
                </label>
              </p>
            ) : null}
            <ul className={styles.rows}>
              {places.map((place) => (
                <li key={place.id}>
                  <span>
                    {label(place.unit)} · {size(place.bytes)}
                  </span>
                  <select
                    aria-label={`${label(place.unit)} storage choice`}
                    data-item={place.id}
                    value={place.target || 'plex'}
                    disabled={
                      disabled ||
                      !(place.online === true || place.disks.length > 0)
                    }
                    onChange={chooseLocation}
                  >
                    <option value="plex">{choices.plex}</option>
                    <option value="both">{choices.both}</option>
                    <option value="disks">{choices.disks}</option>
                  </select>
                  <span data-status={place.target || 'none'}>
                    {where(
                      place,
                      pending.some(
                        (row) =>
                          row.operation === 'archive' &&
                          !row.cancel_requested &&
                          label(row.unit) === label(place.unit)
                      )
                    )}
                  </span>
                </li>
              ))}
            </ul>
            {view.receipts.length ? <h4>Verified disk copies</h4> : null}
            <ul className={styles.rows}>
              {view.receipts.map((receipt) => (
                <li key={receipt.receipt_id}>
                  <span>
                    {label(receipt.unit)} · {receipt.disk} ·{' '}
                    {size(receipt.bytes)} · verified{' '}
                    {new Date(receipt.verified_at * 1000).toLocaleDateString()}
                  </span>
                  <Button
                    isDisabled={disabled}
                    data-receipt={receipt.receipt_id}
                    onPress={chooseRestore}
                  >
                    Restore to Plex storage
                  </Button>
                </li>
              ))}
            </ul>
            {pending.length ? <h4>Transfer requests</h4> : null}
            <ul className={styles.rows} aria-live="polite">
              {pending.map((row) => {
                const job = jobs.get(row.request_id);
                return (
                  <li key={row.request_id}>
                    <span>
                      {label(row.unit)} ·{' '}
                      {row.operation === 'archive' ? 'Copy to disk' : 'Restore'}{' '}
                      ·{' '}
                      {row.cancel_requested
                        ? 'Cancellation requested'
                        : job?.reason ||
                          job?.stage ||
                          job?.state ||
                          'Queued behind higher-priority backups'}
                      {job?.progress && job.progress.bytes_total > 0
                        ? ` · ${
                            job.progress.stage === 'readback'
                              ? 'Verifying'
                              : 'Copying'
                          } ${Math.min(
                            100,
                            Math.floor(
                              (100 * job.progress.bytes_done) /
                                job.progress.bytes_total
                            )
                          )}%`
                        : null}
                    </span>
                    <Button
                      isDisabled={disabled || row.cancel_requested}
                      data-request={row.request_id}
                      onPress={cancel}
                    >
                      Cancel request
                    </Button>
                  </li>
                );
              })}
            </ul>
            {selection ? (
              <div
                className={styles.review}
                role="group"
                aria-label="Review storage choice"
              >
                <p>
                  {selection.operation === 'location' && selection.target
                    ? questions[selection.target](selection.label)
                    : `Restore ${selection.label}? Existing different files will be preserved.`}
                </p>
                {selection.operation === 'location' && selection.target ? (
                  <p>{effects[selection.target]}</p>
                ) : null}
                {selection.excluded?.length ? (
                  <p>
                    Not included: {selection.excluded.join(', ')}. These are not
                    complete on Plex.
                  </p>
                ) : null}
                <p>
                  The faults dashboard will request any disk change that is
                  needed.
                </p>
                {!selectionValid ? (
                  <p role="alert">
                    This selection changed. Refresh and select it again.
                  </p>
                ) : null}
                <Button
                  isDisabled={disabled || !selectionValid}
                  onPress={confirm}
                >
                  Confirm{' '}
                  {selection.operation === 'restore' ? 'restore' : 'choice'}
                </Button>
                <Button isDisabled={busy} onPress={back}>
                  Back
                </Button>
              </div>
            ) : null}
          </>
        ) : null}
      </div>
    </FieldSet>
  );
}

export default function OfflineStorage(props: Props) {
  return (
    <StoragePanel
      key={`${props.app}:${props.itemId}:${props.externalId}`}
      {...props}
    />
  );
}
