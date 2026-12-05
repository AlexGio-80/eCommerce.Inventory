import { Component } from '@angular/core';
import { CommonModule } from '@angular/common';
import { MatIconModule } from '@angular/material/icon';
import { ICellRendererAngularComp } from 'ag-grid-angular';
import { ICellRendererParams } from 'ag-grid-community';

/** Parametri della colonna: quale icona mostrare quando il valore è vero. */
export interface BoolIconParams {
  icon: string;
  color: string;
  title: string;
}

/**
 * Valore sì/no come icona, vuoto quando è no. Generalizza l'icona del foil degli "Articoli da
 * preparare" a firmata e alterata: `cellRendererParams: { icon, color, title }`.
 */
@Component({
  selector: 'app-bool-icon-cell-renderer',
  standalone: true,
  imports: [CommonModule, MatIconModule],
  template: `
    <div class="bool-icon-cell" *ngIf="value" [title]="cfg.title">
      <mat-icon [style.color]="cfg.color">{{ cfg.icon }}</mat-icon>
    </div>
  `,
  styles: [`
    .bool-icon-cell {
      display: flex;
      align-items: center;
      justify-content: center;
      height: 100%;
    }
    mat-icon {
      font-size: 18px;
      height: 18px;
      width: 18px;
    }
  `]
})
export class BoolIconCellRendererComponent implements ICellRendererAngularComp {
  value = false;
  cfg: BoolIconParams = { icon: 'check', color: '#616161', title: '' };

  agInit(params: ICellRendererParams & BoolIconParams): void {
    this.setParams(params);
  }

  refresh(params: ICellRendererParams & BoolIconParams): boolean {
    this.setParams(params);
    return true;
  }

  private setParams(params: ICellRendererParams & BoolIconParams): void {
    this.value = !!params.value;
    this.cfg = { icon: params.icon, color: params.color, title: params.title };
  }
}
