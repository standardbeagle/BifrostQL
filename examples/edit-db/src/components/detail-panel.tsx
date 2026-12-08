import { useId, useState } from 'react';
import { Table } from '../types/schema';
import { useSchema } from '../hooks/useSchema';
import { useRowLabel } from '../hooks/useRowLabel';
import { TableView } from '../table-view';
import { M2mPanel } from './m2m-panel';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { ChevronDown, ChevronUp, PanelRight, X } from 'lucide-react';
import type { DrillFrame } from '../lib/drill-stack';
import { isComposite } from '../lib/fk';
import { detailTabs, type DetailTab } from '../lib/m2m';

interface DetailPanelProps {
    parentTable: Table;
    selectedRowId: string;
    onClose?: () => void;
    onOpenColumn?: (panel: DrillFrame) => void;
    /**
     * Controlled collapse, for a host that sizes the panel: collapsed, the
     * panel is its header alone, and the host must give the space back (a
     * fixed-height host left the body's height as blank space).
     */
    collapsed?: boolean;
    onCollapsedChange?: (collapsed: boolean) => void;
}

/** A child collection tab's destination table; a m2m tab's target table. */
function tabTargetTable(tab: DetailTab): string {
    return tab.kind === 'child' ? tab.join.destinationTable : tab.m2m.targetTable;
}

export function DetailPanel({ parentTable, selectedRowId, onClose, onOpenColumn, collapsed: collapsedProp, onCollapsedChange }: DetailPanelProps) {
    const schema = useSchema();
    const tabs = detailTabs(parentTable);
    const [activeKey, setActiveKey] = useState<string>(tabs[0]?.key ?? '');
    const [collapsedState, setCollapsedState] = useState(false);
    const collapsed = collapsedProp ?? collapsedState;
    const setCollapsed = (next: boolean) => {
        setCollapsedState(next);
        onCollapsedChange?.(next);
    };
    // Selection within this panel's child table, used to drill the next level
    // deeper (a nested DetailPanel beneath). Cleared whenever the parent row or
    // active tab changes so a stale id can't filter the wrong table.
    const [childSelectedRowId, setChildSelectedRowId] = useState<string | null>(null);

    const activeTab = tabs.find((t) => t.key === activeKey) ?? tabs[0];

    const [selectionScope, setSelectionScope] = useState({ activeKey, selectedRowId });
    if (selectionScope.activeKey !== activeKey || selectionScope.selectedRowId !== selectedRowId) {
        setSelectionScope({ activeKey, selectedRowId });
        setChildSelectedRowId(null);
    }

    // The selected row's label, for the drill breadcrumb (`from Customer Ashgrove
    // School` rather than `#8`); undefined keeps the key.
    const selectedRowLabel = useRowLabel(schema, parentTable, selectedRowId);

    // ids are per panel instance: detail panels nest, one per drill level.
    const idBase = useId();
    const tabId = (key: string) => `${idBase}-tab-${key.replace(/[^A-Za-z0-9_-]/g, '_')}`;
    const panelId = `${idBase}-panel`;

    if (tabs.length === 0 || !schema.data) return null;

    // Child-collection tabs can recurse; m2m tabs render the junction-skipping panel.
    const childTable = activeTab.kind === 'child'
        ? schema.findTable(activeTab.join.destinationTable)
        : undefined;
    // When the child table is itself a parent of other tables, selecting one of
    // its rows opens the next level beneath (recursion terminates at leaf tables).
    const childHasMultiJoins = (childTable?.multiJoins?.length ?? 0) > 0;

    return (
        // No overflow-hidden here: the outermost detail region (data-panel)
        // owns scrolling, and each level contributes a minimum height below.
        // Clipping at every level is what made nesting invisible — level 2
        // rendered at ~70px, which reads as "drill-down stops at one level".
        <div className="border-t-2 border-primary/20 flex flex-col flex-1 shrink-0">
            <div className="flex items-center gap-1 px-2 py-1 bg-muted/30 border-b border-border shrink-0">
                <Button
                    variant="ghost"
                    size="icon-sm"
                    onClick={() => setCollapsed(!collapsed)}
                    aria-label={collapsed ? 'Expand detail panel' : 'Collapse detail panel'}
                    title={collapsed ? 'Expand detail panel' : 'Collapse detail panel'}
                >
                    {collapsed ? <ChevronUp className="size-3.5" /> : <ChevronDown className="size-3.5" />}
                </Button>
                <span className="text-xs text-muted-foreground mr-1">Detail:</span>
                {/* A tablist (WCAG 4.1.2): arrows move between tabs, Tab moves on
                    to the panel. Each tab's side-column button stays a separate stop. UI-060. */}
                <div
                    role="tablist"
                    aria-label="Related records"
                    className="flex items-center gap-0.5 overflow-x-auto"
                    onKeyDown={(e) => {
                        const keys = ['ArrowRight', 'ArrowLeft', 'Home', 'End'];
                        if (!keys.includes(e.key) || (e.target as HTMLElement).getAttribute('role') !== 'tab') return;
                        e.preventDefault();
                        const i = tabs.findIndex((t) => t.key === activeTab.key);
                        const next = e.key === 'Home' ? 0
                            : e.key === 'End' ? tabs.length - 1
                            : (i + (e.key === 'ArrowRight' ? 1 : -1) + tabs.length) % tabs.length;
                        setActiveKey(tabs[next].key);
                        document.getElementById(tabId(tabs[next].key))?.focus();
                    }}
                >
                    {tabs.map((tab) => {
                        const table = schema.findTable(tabTargetTable(tab));
                        const label = table?.label ?? tabTargetTable(tab);
                        const isActive = tab.key === activeTab.key;
                        return (
                            <Button
                                key={tab.key}
                                role="tab"
                                id={tabId(tab.key)}
                                aria-selected={isActive}
                                aria-controls={isActive ? panelId : undefined}
                                tabIndex={isActive ? 0 : -1}
                                variant={isActive ? 'secondary' : 'ghost'}
                                size="sm"
                                className={cn('text-xs h-7 px-2.5', isActive && 'font-semibold')}
                                onClick={() => setActiveKey(tab.key)}
                            >
                                {label}
                            </Button>
                        );
                    })}
                </div>
                {/* Outside the tablist (a tablist holds only tabs), for the active
                    tab, and always visible: it was a hover-only button per tab. */}
                {onOpenColumn && activeTab.kind === 'child' && (
                    <Button
                        variant="ghost"
                        size="icon-sm"
                        className="shrink-0"
                        onClick={() => onOpenColumn({
                            tableName: activeTab.join.destinationTable,
                            filterTable: parentTable.name,
                            filterId: selectedRowId,
                            filterLabel: selectedRowLabel,
                            // filterColumn (the child destination column) only
                            // disambiguates when the parent has multiple
                            // multi-joins to the same child; the MODEL B
                            // traversal scopes by the parent PK regardless.
                            ...(isComposite(activeTab.join)
                                ? {}
                                : { filterColumn: activeTab.join.destinationColumnNames[0] }),
                        })}
                        aria-label="Open in side column"
                        title="Open in side column"
                    >
                        <PanelRight className="size-3" />
                    </Button>
                )}
                {onClose && (
                    <Button
                        variant="ghost"
                        size="icon-sm"
                        onClick={onClose}
                        className="ml-auto shrink-0"
                        aria-label="Close detail panel"
                        title="Close detail panel"
                    >
                        <X className="size-3.5" />
                    </Button>
                )}
            </div>
            {!collapsed && (
                <div id={panelId} role="tabpanel" aria-labelledby={tabId(activeTab.key)} className="flex-1 flex flex-col">
                    {activeTab.kind === 'child' && !childTable ? (
                        // The child's destination table isn't in the published schema
                        // (e.g. hidden by visibility metadata) — show a notice instead
                        // of dereferencing an undefined table and crashing.
                        <div className="p-4 text-sm text-muted-foreground">
                            This related table is not available.
                        </div>
                    ) : activeTab.kind === 'child' ? (
                        <>
                            {/* No fixed minimum for the whole box: the grid keeps its
                                chrome plus a band of rows (GRID_BODY_MIN_HEIGHT) however
                                far its toolbar wraps, and the detail region scrolls. */}
                            <div className="flex-1 min-w-0 flex flex-col">
                                <TableView
                                    key={`${activeTab.key}-${selectedRowId}`}
                                    table={childTable!}
                                    id={selectedRowId}
                                    // MODEL B: always traverse the parent so the server scopes the
                                    // child rows (including any polymorphic discriminator). filterColumn
                                    // only disambiguates when several multi-joins target the same child.
                                    filterTable={parentTable.name}
                                    {...(isComposite(activeTab.join)
                                        ? {}
                                        : { filterColumn: activeTab.join.destinationColumnNames[0] })}
                                    selectedRowId={childHasMultiJoins ? childSelectedRowId : undefined}
                                    onRowSelect={childHasMultiJoins ? setChildSelectedRowId : undefined}
                                    onOpenColumn={onOpenColumn}
                                />
                            </div>
                            {childHasMultiJoins && childSelectedRowId && (
                                <div className="flex-1 flex flex-col">
                                    <DetailPanel
                                        parentTable={childTable!}
                                        selectedRowId={childSelectedRowId}
                                        onClose={() => setChildSelectedRowId(null)}
                                        onOpenColumn={onOpenColumn}
                                    />
                                </div>
                            )}
                        </>
                    ) : (
                        <M2mPanel
                            key={`${activeTab.key}-${selectedRowId}`}
                            m2m={activeTab.m2m}
                            parentRowId={selectedRowId}
                            onOpenColumn={onOpenColumn}
                        />
                    )}
                </div>
            )}
        </div>
    );
}
