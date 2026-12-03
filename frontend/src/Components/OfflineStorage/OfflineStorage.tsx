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
type Selection = {
  operation: 'archive' | 'archive-series' | 'restore';
  id: string;
  label: string;
  itemIds?: string[];
  excluded?: string[];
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
                    'If-Match': current.revision,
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
  const showItems = view?.items.filter((item) => item.available) || [];
  const selectionValid =
    !selection ||
    (selection.operation === 'archive-series'
      ? !view?.catalog_stale && showItems.length === selection.itemIds?.length &&
        showItems.every((item) => selection.itemIds?.includes(item.id))
      : selection.operation === 'archive'
      ? !view?.catalog_stale &&
        view?.items.some((item) => item.id === selection.id && item.available)
      : view?.receipts.some((receipt) => receipt.receipt_id === selection.id));

  const chooseSeries = useCallback(() => {
    if (view && app === 'sonarr') {
      const selected = view.items.filter((item) => item.available);
      setMutationError('');
      setSelection({ operation: 'archive-series', id: 'series',
        label: `${selected.length} complete seasons (${size(selected.reduce((sum, i) => sum + i.bytes, 0))})`,
        itemIds: selected.map((item) => item.id),
        excluded: view.items.filter((item) => !item.available).map((item) => label(item.unit)),
      });
    }
  }, [view, app]);

  const refresh = useCallback(() => {
    setMutationError('');
    setSelection(null);
    request();
  }, [request]);
  const back = useCallback(() => {
    setSelection(null);
  }, []);
  const chooseArchive = useCallback(
    (event: React.SyntheticEvent) => {
      const id = (event.currentTarget as HTMLElement).dataset.item;
      const selected = view?.items.find((item) => item.id === id);
      if (selected) {
        setMutationError('');
        setSelection({
          operation: 'archive',
          id: selected.id,
          label: label(selected.unit),
        });
      }
    },
    [view]
  );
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
        selection.operation === 'archive-series'
          ? { item_ids: selection.itemIds }
          : selection.operation === 'archive'
          ? { item_id: selection.id }
          : { receipt_id: selection.id }
      );
    }
  }, [selection, selectionValid, send]);

  return (
    <FieldSet legend="Offline disk storage">
      <div className={styles.panel}>
        <p>
          Store a verified copy on a backup disk, or bring a stored copy back to
          Plex storage.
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
            {app === 'sonarr' && view.items.length > 0 ? (
              <div>
                <Button isDisabled={disabled || view.catalog_stale || showItems.length === 0}
                  onPress={chooseSeries}>
                  Store entire show on disk
                </Button>
                <p>{showItems.length} complete seasons available · {size(showItems.reduce((sum, i) => sum + i.bytes, 0))}</p>
                {view.items.some((item) => !item.available) ? (
                  <p>Incomplete seasons and specials are listed below and will be excluded from this copy.</p>
                ) : null}
              </div>
            ) : null}
            <ul className={styles.rows}>
              {view.items.map((item) => (
                <li key={item.id}>
                  <span>
                    {label(item.unit)} · {size(item.bytes)}
                  </span>
                  <Button
                    isDisabled={
                      disabled ||
                      view.catalog_stale ||
                      !item.available ||
                      pending.some(
                        (q) =>
                          q.operation === 'archive' &&
                          label(q.unit) === label(item.unit)
                      )
                    }
                    data-item={item.id}
                    onPress={chooseArchive}
                  >
                    Store on a disk
                  </Button>
                  {!item.available ? <span>{item.reason}</span> : null}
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
                      {row.operation === 'archive' ? 'Store' : 'Restore'} ·{' '}
                      {row.cancel_requested
                        ? 'Cancellation requested'
                        : job?.reason ||
                          job?.stage ||
                          job?.state ||
                          'Queued behind higher-priority backups'}
                      {job?.progress && job.progress.bytes_total > 0 ? (
                        ` · ${job.progress.stage === 'readback' ? 'Verifying' : 'Copying'} ${Math.min(100, Math.floor(100 * job.progress.bytes_done / job.progress.bytes_total))}%`
                      ) : null}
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
                aria-label="Review storage request"
              >
                <p>
                  {selection.operation !== 'restore'
                    ? `Store ${selection.label} on an offline disk? The current online copy stays in place.`
                    : `Restore ${selection.label}? Existing different files will be preserved.`}
                </p>
                {selection.excluded?.length ? <p>Excluded: {selection.excluded.join(', ')}. These are not complete online seasons.</p> : null}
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
                  {selection.operation !== 'restore' ? 'storage' : 'restore'}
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
