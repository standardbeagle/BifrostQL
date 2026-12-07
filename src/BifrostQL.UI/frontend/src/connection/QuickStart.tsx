import React, { useState } from 'react';
import { QuickStartSchema, DataSize, QuickStartProps } from './types';

interface SchemaInfo {
  id: QuickStartSchema;
  icon: string;
  name: string;
  description: string;
  features: string;
  /** Seed sizes the host ships (Schemas/<id>-seed-<size>.sql); pinned by QuickStart.test.tsx. */
  sizes: readonly DataSize[];
}

const BOTH: readonly DataSize[] = ['sample', 'full'];
const SAMPLE_ONLY: readonly DataSize[] = ['sample'];

const SCHEMAS: SchemaInfo[] = [
  {
    id: 'blog',
    icon: '\u270D',
    name: 'Blog',
    description: 'Posts, authors, comments & tags',
    features: 'Many-to-many joins, nested comments, status filtering',
    sizes: BOTH,
  },
  {
    id: 'ecommerce',
    icon: '\uD83D\uDED2',
    name: 'E-commerce',
    description: 'Products, orders, customers & reviews',
    features: 'Composite relationships, nullable FKs, numeric filtering',
    sizes: BOTH,
  },
  {
    id: 'crm',
    icon: '\uD83E\uDD1D',
    name: 'CRM',
    description: 'Contacts, companies, deals & activities',
    features: 'Self-referencing hierarchy, polymorphic notes, pipeline stages',
    sizes: BOTH,
  },
  {
    id: 'classroom',
    icon: '\uD83C\uDF93',
    name: 'Classroom',
    description: 'Courses, students, assignments & grades',
    features: 'Junction tables with data, date ranges, grade aggregation',
    sizes: BOTH,
  },
  {
    id: 'project-tracker',
    icon: '\uD83D\uDCCB',
    name: 'Project Tracker',
    description: 'Asana-style tasks, projects & workflows',
    features: 'Hierarchical subtasks, multi-assignee RACI, kanban status',
    sizes: BOTH,
  },
  {
    id: 'sqlite-advanced',
    icon: '\uD83D\uDCE1',
    name: 'IoT Sensors',
    description: 'Sensors, readings, JSON configs & file attachments',
    features: 'JSON documents, images & PDFs in blob columns, generated columns',
    sizes: BOTH,
  },
  {
    id: 'org-model',
    icon: '\uD83C\uDFE2',
    name: 'Org Model',
    description: 'Tenants, roles, permissions, users & memberships',
    features: 'Multi-tenant foundation, invitations, audit log (sample data only)',
    sizes: SAMPLE_ONLY,
  },
  {
    id: 'membership-manager',
    icon: '\uD83C\uDFDF',
    name: 'Membership Manager',
    description: 'Households, members, plans, dues & events',
    features: 'Built on the org model: invoices, payments, RSVPs, attendance (sample data only)',
    sizes: SAMPLE_ONLY,
  },
];

export { SCHEMAS as QUICKSTART_SCHEMAS };

/** A template's display name ("IoT Sensors"), not its resource slug ("sqlite-advanced"). */
export function quickStartLabel(schema: QuickStartSchema): string {
  return SCHEMAS.find((s) => s.id === schema)?.name ?? schema;
}

/** The welcome card's line about the templates, counted from the list above so it cannot go stale. */
export function quickStartSummary(): string {
  const names = SCHEMAS.slice(0, 3).map((s) => s.name).join(', ');
  return `Choose from ${SCHEMAS.length} example databases: ${names} and more.`;
}

export const QuickStart: React.FC<QuickStartProps> = ({
  onLaunch,
  onBack,
  isLaunching,
  launchProgress,
}) => {
  const [selectedSchema, setSelectedSchema] = useState<QuickStartSchema | null>(null);
  const [dataSize, setDataSize] = useState<DataSize>('sample');

  // A sample-only template has no full dataset: the option is disabled for it, and
  // choosing it while "Full dataset" is set falls back to sample rather than
  // launching an empty database.
  const fullOffered = !selectedSchema || SCHEMAS.find((s) => s.id === selectedSchema)!.sizes.includes('full');
  const selectSchema = (id: QuickStartSchema) => {
    setSelectedSchema(id);
    if (!SCHEMAS.find((s) => s.id === id)!.sizes.includes(dataSize)) setDataSize('sample');
  };

  const handleLaunch = () => {
    if (selectedSchema) {
      onLaunch(selectedSchema, dataSize);
    }
  };

  return (
    <div className="quickstart" role="region" aria-label="Quick Start">
      <button
        type="button"
        className="quickstart__back"
        onClick={onBack}
        disabled={isLaunching}
      >
        &larr; Back
      </button>

      <div className="quickstart__header">
        <h2 className="quickstart__title">Quick Start</h2>
        <p className="quickstart__subtitle">
          Select a schema template to explore with GraphQL.
        </p>
      </div>

      <div className="quickstart__grid">
        {SCHEMAS.map((schema) => (
          <button
            key={schema.id}
            type="button"
            className={`quickstart-card${selectedSchema === schema.id ? ' quickstart-card--selected' : ''}`}
            onClick={() => !isLaunching && selectSchema(schema.id)}
            disabled={isLaunching}
            aria-pressed={selectedSchema === schema.id}
          >
            {selectedSchema === schema.id && (
              <span className="quickstart-card__selected" aria-hidden="true">{'\u2713'} Selected</span>
            )}
            <span className="quickstart-card__icon" aria-hidden="true">{schema.icon}</span>
            <span className="quickstart-card__name">{schema.name}</span>
            <span className="quickstart-card__description">{schema.description}</span>
            <span className="quickstart-card__features">{schema.features}</span>
          </button>
        ))}
      </div>

      <fieldset className="quickstart__data-size" disabled={isLaunching}>
        <legend className="quickstart__data-size-legend">Data Size</legend>
        <div className="quickstart__radio-group">
          <label className="quickstart__radio-label">
            <input
              type="radio"
              name="dataSize"
              value="sample"
              checked={dataSize === 'sample'}
              onChange={() => setDataSize('sample')}
            />
            <span className="quickstart__radio-text">
              <strong>Sample data</strong> (~50 rows/table)
            </span>
          </label>
          <label className="quickstart__radio-label">
            <input
              type="radio"
              name="dataSize"
              value="full"
              checked={dataSize === 'full'}
              onChange={() => setDataSize('full')}
              disabled={!fullOffered}
            />
            <span className="quickstart__radio-text">
              <strong>Full dataset</strong> (~500-1000 rows/table)
              {!fullOffered && ' — not available for this template'}
            </span>
          </label>
        </div>
        <p className="quickstart__data-size-hint">
          Sample is great for demos. Full dataset makes filtering and pagination meaningful.
        </p>
      </fieldset>

      <div className="quickstart__launch">
        {isLaunching ? (
          <div className="quickstart__progress">
            <div className="quickstart__progress-bar">
              <div className="quickstart__progress-fill" />
            </div>
            <p className="quickstart__progress-text">{launchProgress || 'Starting...'}</p>
          </div>
        ) : (
          <>
            <button
              type="button"
              className="quickstart__launch-btn"
              onClick={handleLaunch}
              disabled={!selectedSchema}
              aria-describedby={selectedSchema ? undefined : 'quickstart-launch-hint'}
            >
              Launch
            </button>
            {!selectedSchema && (
              <p id="quickstart-launch-hint" className="quickstart__launch-hint">
                Choose a template above to launch it.
              </p>
            )}
          </>
        )}
      </div>
    </div>
  );
};

export default QuickStart;
