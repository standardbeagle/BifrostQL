import { InventoryScreen } from './InventoryScreen';

export function App() {
  return (
    <div className="shell">
      <header className="bar">
        <span className="logo">Hartwell</span>
        <span className="crumb">Inventory</span>
      </header>
      <InventoryScreen />
    </div>
  );
}
