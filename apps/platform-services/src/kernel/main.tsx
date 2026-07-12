import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { KernelApp } from './KernelApp.js';
import '../shared.css';

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <KernelApp />
  </StrictMode>,
);
