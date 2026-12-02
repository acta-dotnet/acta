// Importing the appearance authority loads, applies, and persists settings before mount.
import './theme/appearance';

import { mount } from 'svelte';
import App from './App.svelte';
import './design/tokens.css';
import './design/base.css';
import './design/shell.css';
import './design/surfaces.css';

mount(App, { target: document.getElementById('app')! });
