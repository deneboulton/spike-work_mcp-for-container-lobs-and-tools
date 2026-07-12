import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App.js';
import { bootPlatform } from './boot.js';
import './styles.css';

void bootPlatform().catch((err) => {
  console.error('platform boot failed', err);
});

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
