import { BifrostTable } from '@bifrostql/react';
export function OrdersTable() {
  return (
    <BifrostTable
      table="orders"
      rowKey="id"
      columns={[
        { field: 'id', header: 'Order', sortable: true },
        { field: 'customers.name', header: 'Customer', sortable: true },
        { field: 'region', header: 'Region', sortable: true },
        { field: 'status', header: 'Status', sortable: true },
      ]}
    />
  );
}
