import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { HttpClientTestingModule } from '@angular/common/http/testing';
import { RouterTestingModule } from '@angular/router/testing';
import { ActivatedRoute } from '@angular/router';
import { of } from 'rxjs';
import { AdminCompanyDetailsComponent } from './admin-company-details.component';
import { AdminLayoutComponent } from '../components/admin-layout.component';
import { AdminService } from '../services/admin.service';

@Component({ selector: 'admin-layout', standalone: true, template: '<ng-content></ng-content>' })
class MiseEnPageFactice {}

/** Règle n°17 : dans le cycle automatique GPA, ni échéance ni règlement posés à la main. */
describe('AdminCompanyDetailsComponent — abonnement GPA automatique', () => {
  let fixture: any;

  const afficher = async (societe: any): Promise<HTMLElement> => {
    (globalThis as any).fetch = jest.fn(() => Promise.resolve({ ok: false }));
    const admin = {
      getClient: jest.fn(() => of({ id: 7, name: 'Client', email: 'a@client.test', status: 'active' })),
      getVehicles: jest.fn(() => of([])), getCompanyRoles: jest.fn(() => of([])), getCompanyUsers: jest.fn(() => of([])),
      getSociete: jest.fn(() => of({ subscriptionExpiresAt: '2027-06-01T00:00:00Z', ...societe })),
      getAdminUser: jest.fn(() => null), isRestricted: jest.fn(() => false), canAccessScreen: jest.fn(() => true),
      getBillingOverview: jest.fn(() => of({ count: 0, items: [] }))
    };
    await TestBed.configureTestingModule({
      imports: [HttpClientTestingModule, RouterTestingModule, AdminCompanyDetailsComponent],
      providers: [
        { provide: AdminService, useValue: admin },
        { provide: ActivatedRoute, useValue: { params: of({ id: '7' }), snapshot: { paramMap: new Map(), queryParamMap: new Map() } } }
      ]
    }).overrideComponent(AdminCompanyDetailsComponent, {
      remove: { imports: [AdminLayoutComponent] }, add: { imports: [MiseEnPageFactice] }
    }).compileComponents();
    fixture = TestBed.createComponent(AdminCompanyDetailsComponent);
    fixture.detectChanges();
    return fixture.nativeElement;
  };

  afterEach(() => fixture?.destroy());

  it('client GPA : ni date ni « Marquer comme payé », le chemin des commandes est indiqué', async () => {
    const el = await afficher({ selfServiceSubscription: true, automatedSubscription: true });
    expect(el.querySelector('.btn-paid')).toBeNull();
    expect(el.querySelector('input[type="date"]')).toBeNull();
    expect(el.textContent).toContain('Commandes clients');
  });

  it('client GPS : les commandes manuelles restent', async () => {
    const el = await afficher({ selfServiceSubscription: false, automatedSubscription: false });
    expect(el.querySelector('.btn-paid')).not.toBeNull();
    expect(el.querySelector('input[type="date"]')).not.toBeNull();
    expect(el.textContent).not.toContain('compte de démonstration');
  });
});
