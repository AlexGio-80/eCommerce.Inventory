import { Component } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ICellRendererAngularComp } from 'ag-grid-angular';
import { ICellRendererParams } from 'ag-grid-community';

/**
 * Lingua → bandiera di flag-icons (caricato dal CDN in index.html). Card Trader e le inserzioni
 * salvano a volte il codice ("en", "zh-CN", "kr"), a volte il nome ("Italian"): valgono entrambi.
 */
const FLAGS: Record<string, string> = {
  'en': 'us', 'english': 'us',
  'it': 'it', 'italian': 'it',
  'fr': 'fr', 'french': 'fr',
  'de': 'de', 'german': 'de',
  'es': 'es', 'spanish': 'es',
  'pt': 'pt', 'portuguese': 'pt',
  'ja': 'jp', 'jp': 'jp', 'japanese': 'jp',
  'ru': 'ru', 'russian': 'ru',
  'zh': 'cn', 'cn': 'cn', 'zh-cn': 'cn', 'chinese': 'cn',
  'zh-tw': 'tw', 'tw': 'tw',
  'ko': 'kr', 'kr': 'kr', 'korean': 'kr'
};

/** Bandiera della lingua; se la lingua non è nota resta la scritta. Il nome è nel tooltip. */
@Component({
  selector: 'app-language-cell-renderer',
  standalone: true,
  imports: [CommonModule],
  template: `
    <div class="language-cell" [title]="value">
      <span *ngIf="flag; else text" [class]="'fi fi-' + flag"></span>
      <ng-template #text>{{ value }}</ng-template>
    </div>
  `,
  styles: [`
    .language-cell {
      display: flex;
      align-items: center;
      height: 100%;
    }
    .fi {
      font-size: 1.2em;
      border-radius: 2px;
      box-shadow: 0 1px 2px rgba(0,0,0,0.2);
    }
  `]
})
export class LanguageCellRendererComponent implements ICellRendererAngularComp {
  value = '';
  flag: string | null = null;

  agInit(params: ICellRendererParams): void {
    this.setParams(params);
  }

  refresh(params: ICellRendererParams): boolean {
    this.setParams(params);
    return true;
  }

  private setParams(params: ICellRendererParams): void {
    this.value = (params.value ?? '').toString();
    this.flag = FLAGS[this.value.toLowerCase()] ?? null;
  }
}
