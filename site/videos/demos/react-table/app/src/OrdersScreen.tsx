import { BifrostTable, buildUpdateMutation, useBifrostMutation } from '@bifrostql/react';

export function OrdersScreen() {
  const update = useBifrostMutation(buildUpdateMutation('orders'), {
    invalidateQueries: ['orders'],
  });

  return (
    <BifrostTable
      table="orders"
      columns={[
        { field: 'id', header: 'Order', sortable: true },
        { field: 'customers.name', header: 'Customer', sortable: true },
        { field: 'customer_id', header: 'Customer no.' },
        { field: 'region', header: 'Region', sortable: true },
        { field: 'status', header: 'Status', sortable: true },
      ]}
      searchFields={['status', 'customers.name']}
      onRowUpdate={async (row, changes) => {
        await update.mutateAsync({ detail: { id: row.id, ...changes } });
      }}
    />
  );
}
