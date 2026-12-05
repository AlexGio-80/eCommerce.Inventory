import { Component } from '@angular/core';
import { ICellRendererAngularComp } from 'ag-grid-angular';
import { ICellRendererParams } from 'ag-grid-community';

/**
 * Lingua per esteso. Card Trader e le inserzioni salvano a volte il nome ("Italian"), a volte il
 * codice ("it", "zh-CN", "kr"): i codici noti si traducono, gli altri restano come sono.
 */
const LANGUAGE_NAMES: Record<string, string> = {
  'en': 'English',
  'it': 'Italian',
  'fr': 'French',
  'de': 'German',
  'es': 'Spanish',
  'pt': 'Portuguese',
  'ja': 'Japanese',
  'jp': 'Japanese',
  'ru': 'Russian',
  'zh': 'Chinese',
  'cn': 'Chinese',
  'zh-cn': 'Chinese (S)',
  'zh-tw': 'Chinese (T)',
  'tw': 'Chinese (T)',
  'ko': 'Korean',
  'kr': 'Korean'
};

@Component({
  selector: 'app-language-cell-renderer',
  standalone: true,
  template: `<span [title]="params.value ?? ''">{{ label }}</span>`
})
export class LanguageCellRendererComponent implements ICellRendererAngularComp {
  params!: ICellRendererParams;
  label = '';

  agInit(params: ICellRendererParams): void {
    this.setParams(params);
  }

  refresh(params: ICellRendererParams): boolean {
    this.setParams(params);
    return true;
  }

  private setParams(params: ICellRendererParams): void {
    this.params = params;
    const value = (params.value ?? '').toString();
    this.label = LANGUAGE_NAMES[value.toLowerCase()] ?? value;
  }
}
