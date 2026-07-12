import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App.js';
import { bootPlatform } from './platform/boot.js';
import './styles.css';

// Kick off platform connection + capability registration immediately; the UI
// renders regardless and reflects connection state as it changes.
void bootPlatform().catch((err) => {
  console.error('platform boot failed', err);
});

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
