import { useEffect, useId, useState } from 'react';
import { isNativeSaveAvailable, saveTextFileNative } from '../../lib/file-bridge';
import { dbaSpace } from '../dba-bridge';
import { DbaRequestStatus, DbaSectionView } from '../DbaUnavailableCard';
import type { DbaNodeRef } from '../types';
import { useDbaRequest } from '../useDbaRequest';
import { UTF8_BOM } from '@standardbeagle/edit-db';
import { breadcrumb, cells, hasFragmentation, nodeAt, toCsv, type SpaceColour, type SpaceMeasure } from '../viz/space-model';
import { Treemap } from '../viz/Treemap';
import { formatBytes } from '../bytes';
import { plural } from '../../lib/plural';

/**
 * The space map (spec 2d): a treemap of one level of `dba-space` (database → schema → table →
 * index → partition), area by reserved or used bytes, colour by unused share (or measured
 * fragmentation when the host knows it). Click a cell, or its Drill button in the table, to go
 * down; the breadcrumb goes back up. The data table is the accessible equivalent and the CSV
 * source.
 */
export function SpaceView({ root, rootLabel, onClearRoot }: { root: DbaNodeRef | null; rootLabel: string | null; onClearRoot: () => void }) {
  const request = useDbaRequest((signal) => dbaSpace({ root, depth: 4 }, { signal }), [root?.id ?? null]);
  const [path, setPath] = useState<number[]>([]);
  const [measure, setMeasure] = useState<SpaceMeasure>('reserved');
  const [colour, setColour] = useState<SpaceColour>('unused');
  const [showTable, setShowTable] = useState(false);
  const [saveNote, setSaveNote] = useState<string | null>(null);
  const tableId = useId();

  useEffect(() => setPath([]), [root?.id]);

  return (
    <div className="dba-explorer-space">
      <div className="dba-explorer-toolbar" role="toolbar" aria-label="Space map options">
        {rootLabel && (
          <span className="dba-explorer-space__root">
            Rooted at {rootLabel} <button type="button" className="dba-link-button" onClick={onClearRoot}>whole database</button>
          </span>
        )}
        <fieldset className="dba-explorer-toggle">
          <legend className="dba-visually-hidden">Area</legend>
          {(['reserved', 'used'] as const).map((m) => (
            <button key={m} type="button" aria-pressed={measure === m} className="dba-explorer-toggle__btn" onClick={() => setMeasure(m)}>
              {m === 'reserved' ? 'Reserved' : 'Used'}
            </button>
          ))}
        </fieldset>
        <fieldset className="dba-explorer-toggle">
          <legend className="dba-visually-hidden">Colour</legend>
          <button type="button" aria-pressed={colour === 'unused'} className="dba-explorer-toggle__btn" onClick={() => setColour('unused')}>Unused share</button>
          {request.data?.data && hasFragmentation(nodeAt(request.data.data.tree, path).node) && (
            <button type="button" aria-pressed={colour === 'fragmentation'} className="dba-explorer-toggle__btn" onClick={() => setColour('fragmentation')}>Fragmentation</button>
          )}
        </fieldset>
        <button type="button" className="dba-link-button" aria-expanded={showTable} aria-controls={tableId} onClick={() => setShowTable((v) => !v)}>
          {showTable ? 'Hide data table' : 'Show data table'}
        </button>
        <button type="button" className="dba-link-button" onClick={request.reload}>Refresh</button>
      </div>
      <DbaRequestStatus loading={request.loading} error={request.error} onRetry={request.reload} />
      {request.data && (
        <DbaSectionView section={request.data} title="Space map">
          {(space) => {
            const { node, path: at } = nodeAt(space.tree, path);
            const level = cells(node, measure, colour === 'fragmentation' && hasFragmentation(node) ? 'fragmentation' : 'unused');
            const trail = breadcrumb(space.tree, at);
            const exportCsv = () => {
              void saveTextFileNative(`space-${node.name}.csv`, UTF8_BOM + toCsv(level), 'Save space data').then(
                (r) => setSaveNote(r.saved ? 'Saved.' : null),
                () => setSaveNote('The file was not saved.'),
              );
            };
            return (
              <>
                <nav aria-label="Space map level" className="dba-explorer-crumbs">
                  <ol>
                    {trail.map((step, i) => (
                      <li key={step.path.join('.') || 'root'}>
                        {i === trail.length - 1
                          ? <span aria-current="location">{step.name}</span>
                          : <button type="button" className="dba-link-button" onClick={() => setPath(step.path)}>{step.name}</button>}
                      </li>
                    ))}
                  </ol>
                  <span className="dba-status-line">
                    {formatBytes(node.reservedBytes)} reserved, {formatBytes(node.usedBytes)} used
                  </span>
                </nav>
                <Treemap
                  cells={level}
                  measureLabel={measure === 'used' ? 'used space' : 'reserved space'}
                  colourLabel={colour === 'fragmentation' ? 'fragmentation' : 'unused share'}
                  onDrill={(cell) => setPath([...at, cell.index])}
                />
                <p className="dba-explorer-legend" aria-hidden="true">
                  <span className="dba-explorer-legend__swatch dba-explorer-legend__swatch--low" /> {colour === 'fragmentation' ? 'unfragmented' : 'fully used'}
                  <span className="dba-explorer-legend__swatch dba-explorer-legend__swatch--high" /> {colour === 'fragmentation' ? 'fragmented' : 'mostly unused'}
                </p>
                <div id={tableId} hidden={!showTable}>
                  <table className="dba-props dba-explorer-space__table">
                    <caption>{`${node.name}: ${plural(level.length, 'object')}`}</caption>
                    <thead>
                      <tr>
                        <th scope="col">Name</th><th scope="col">Kind</th><th scope="col">Reserved</th><th scope="col">Used</th>
                        <th scope="col">Unused</th><th scope="col">Share</th><th scope="col"><span className="dba-visually-hidden">Drill</span></th>
                      </tr>
                    </thead>
                    <tbody>
                      {level.map((c) => (
                        <tr key={`${c.index}-${c.name}`}>
                          <th scope="row">{c.name}</th>
                          <td>{c.kind}</td>
                          <td>{formatBytes(c.reservedBytes)}</td>
                          <td>{formatBytes(c.usedBytes)}</td>
                          <td>{c.unusedPct === null ? '' : `${c.unusedPct.toFixed(1)} %`}</td>
                          <td>{`${c.share.toFixed(1)} %`}</td>
                          <td>{c.drillable && <button type="button" className="dba-link-button" aria-label={`Open ${c.name}`} onClick={() => setPath([...at, c.index])}>Open</button>}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                  {isNativeSaveAvailable() && <button type="button" className="dba-link-button" onClick={exportCsv}>Export CSV</button>}
                  {saveNote && <span className="dba-status-line" role="status">{saveNote}</span>}
                </div>
              </>
            );
          }}
        </DbaSectionView>
      )}
    </div>
  );
}
