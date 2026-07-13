import { OrderTicket } from './components/OrderTicket.js';
import { QuotePanel } from './components/QuotePanel.js';
import { Blotter } from './components/Blotter.js';
import { BlotterSummary } from './components/BlotterSummary.js';
import { ActivityFeed } from './components/ActivityFeed.js';
import { StatusChips, Clock } from './components/StatusChips.js';

export function App(): React.ReactElement {
  return (
    <div className="app">
      <header className="masthead">
        <h1>
          FX TRADER <span className="accent">▮</span> DESK 7
        </h1>
        <span className="spacer" />
        <StatusChips />
        <Clock />
      </header>
      <main className="main">
        <div className="col">
          <OrderTicket />
          <QuotePanel />
          <BlotterSummary />
        </div>
        <div className="col">
          <Blotter />
        </div>
      </main>
      <ActivityFeed />
    </div>
  );
}
