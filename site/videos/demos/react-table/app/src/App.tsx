import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BifrostProvider } from '@bifrostql/react';
import { OrdersTable } from './OrdersTable';

const queryClient = new QueryClient();

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BifrostProvider config={{ endpoint: '/graphql' }}>
        <OrdersTable />
      </BifrostProvider>
    </QueryClientProvider>
  );
}
